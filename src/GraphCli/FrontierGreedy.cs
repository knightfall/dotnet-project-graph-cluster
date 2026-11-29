using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class Proposal
    {
        public JObject Plan;
        public PlanValidation Validation;
        public readonly Dictionary<string, BatchDecision> Decisions = new Dictionary<string, BatchDecision>(StringComparer.Ordinal);
    }

    internal sealed class BatchDecision
    {
        public string ClosingReason;
        public readonly List<MemberDecision> Members = new List<MemberDecision>();
    }

    internal sealed class MemberDecision
    {
        public string Project, Reason, Module;
        public string[] RelatedProjects, EvidenceIds;
    }

    internal sealed class PlanningProject
    {
        public string Id, Module, Role, Breadth;
        public string[] Subjects, ProductionReferences, TestModules, Risks, EvidenceIds;

        public bool IsProduction => string.IsNullOrEmpty(Role) || Role == "production";
        public string[] PrimaryTargets => Subjects.Length > 0 ? Subjects : ProductionReferences;

        public static Dictionary<string, PlanningProject> Read(JObject graph) =>
            graph["projects"].ToDictionary(p => (string)p["id"], p =>
            {
                var test = p["test"];
                return new PlanningProject
                {
                    Id = (string)p["id"], Module = (string)p["module"],
                    Role = (string)test?["role"], Breadth = (string)test?["breadth"],
                    Subjects = Values(test?["subjects"]),
                    ProductionReferences = Values(test?["productionReferences"]), TestModules = Values(test?["modules"]),
                    Risks = ((JArray)p["risks"] ?? new JArray()).Select(r => (string)r["kind"]).Distinct(StringComparer.Ordinal)
                        .OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                    EvidenceIds = Values(test?["evidenceIds"])
                };
            }, StringComparer.Ordinal);

        private static string[] Values(JToken values) =>
            (values as JArray ?? new JArray()).Values<string>().OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    internal static class FrontierGreedy
    {
        public static Proposal Generate(JObject snapshot, PlanGraph graph)
        {
            var projects = PlanningProject.Read(snapshot);
            var eligible = new HashSet<string>(graph.Scope.Where(id => !graph.Reviews.ContainsKey(id)), StringComparer.Ordinal);
            var topology = new DirectedGraph(eligible, graph.Constraints.Where(e => eligible.Contains(e.From) && eligible.Contains(e.To)));
            var waves = topology.Waves();
            var downstream = eligible.ToDictionary(id => id, id => topology.Walk(new[] { id }).Count - 1, StringComparer.Ordinal);
            var waiting = eligible.ToDictionary(id => id, id => topology.Before(id).Count, StringComparer.Ordinal);
            var ready = new SortedSet<string>(waiting.Where(p => p.Value == 0).Select(p => p.Key),
                Comparer<string>.Create((a, b) =>
                {
                    var wave = waves[a].CompareTo(waves[b]);
                    if (wave != 0) return wave;
                    var impact = downstream[b].CompareTo(downstream[a]);
                    return impact != 0 ? impact : StringComparer.Ordinal.Compare(a, b);
                }));
            var edges = ((JArray)snapshot["edges"]).Where(e => (bool)e["hard"])
                .ToLookup(e => ((string)e["prerequisite"], (string)e["consumer"]));

            var batches = new JArray();
            var result = new Proposal();
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            while (ready.Count > 0)
            {
                var batchId = "B" + (batches.Count + 1).ToString("D3", CultureInfo.InvariantCulture);
                var decision = new BatchDecision();
                result.Decisions.Add(batchId, decision);
                var seed = projects[ready.Min];
                Take(new MemberDecision { Project = seed.Id, Module = seed.Module,
                    Reason = $"Seed selected at project wave {waves[seed.Id]} with {downstream[seed.Id]} distinct downstream projects." });
                while (decision.Members.Count < graph.Cap)
                {
                    var members = decision.Members.Select(d => projects[d.Project]).ToList();
                    var best = ready.Select(id => Rank(seed, projects[id], members, topology, edges))
                        .Where(c => c.Decision != null).OrderBy(c => c.Rank).ThenBy(c => c.Decision.Project, StringComparer.Ordinal).FirstOrDefault();
                    if (best.Decision == null) break;
                    Take(best.Decision);
                }

                decision.ClosingReason = decision.Members.Count == graph.Cap ? "The batch reached the project cap." :
                    ClosingReason(seed, projects, eligible, assigned, waiting, topology);
                batches.Add(new JObject { ["id"] = batchId, ["members"] = new JArray(decision.Members.Select(m => m.Project)) });

                void Take(MemberDecision member)
                {
                    ready.Remove(member.Project);
                    assigned.Add(member.Project);
                    decision.Members.Add(member);
                    foreach (var consumer in topology.After(member.Project))
                        if (--waiting[consumer] == 0) ready.Add(consumer);
                }
            }

            result.Plan = new JObject
            {
                ["kind"] = "plan", ["schemaVersion"] = 1, ["graphFingerprint"] = graph.Fingerprint, ["batches"] = batches,
                ["review"] = new JArray(graph.Reviews.OrderBy(r => r.Key, StringComparer.Ordinal)
                    .Select(r => new JObject { ["project"] = r.Key, ["causeIds"] = new JArray(r.Value) }))
            };
            result.Validation = PlanValidator.Validate(graph, result.Plan);
            if (result.Validation.ExitCode == 3)
                throw new InvalidOperationException("Generated plan failed independent validation: " + string.Join(" ", result.Validation.Errors));
            return result;
        }

        private static (int Rank, MemberDecision Decision) Rank(PlanningProject seed, PlanningProject candidate,
            List<PlanningProject> members, DirectedGraph graph, ILookup<(string, string), JToken> edges)
        {
            if (!seed.IsProduction) return default;
            if (candidate.Role == "test" && candidate.Breadth == "dedicated")
            {
                var matchByModule = seed.Module != null && candidate.TestModules.Contains(seed.Module);
                var matchBySubject = candidate.Subjects.Length == 1 &&
                    members.Any(p => p.IsProduction && candidate.Subjects[0] == p.Id);
                if (matchByModule || matchBySubject)
                {
                    var targets = candidate.PrimaryTargets;
                    var production = members.Where(p => p.IsProduction && targets.Contains(p.Id))
                        .Select(p => p.Id).ToArray();
                    if (production.Length > 0)
                        return (1, Decision(candidate, seed, "Dedicated tests directly reference this batch's production projects.",
                            production, candidate.EvidenceIds));
                }
            }

            if (seed.Module == null) return default;
            var direct = members.Where(p => p.IsProduction && (graph.Before(candidate.Id).Contains(p.Id) ||
                graph.Before(p.Id).Contains(candidate.Id))).Select(p => p.Id).ToArray();
            if (!candidate.IsProduction || seed.Module != candidate.Module ||
                members.Any(p => p.IsProduction && !candidate.Risks.SequenceEqual(p.Risks))) return default;
            if (direct.Length > 0)
                return (2, Decision(candidate, seed, "Direct prerequisite relationship within the seed's feature.",
                    direct, EdgeEvidence(candidate.Id, direct, edges)));

            var siblings = members.Where(p => p.IsProduction && p.Module == seed.Module)
                .SelectMany(p => graph.Before(p.Id).Intersect(graph.Before(candidate.Id), StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            return siblings.Length == 0 ? default :
                (3, Decision(candidate, seed, "Same feature and a shared direct prerequisite.",
                    siblings, EdgeEvidence(candidate.Id, siblings, edges)));
        }

        private static IEnumerable<string> EdgeEvidence(string project, IEnumerable<string> related, ILookup<(string, string), JToken> edges) =>
            related.SelectMany(id => edges[(project,id)].Concat(edges[(id,project)]))
                .SelectMany(edge => (edge["evidenceIds"] as JArray ?? new JArray()).Values<string>());

        private static MemberDecision Decision(PlanningProject candidate, PlanningProject seed, string reason,
            string[] related, IEnumerable<string> evidence) =>
            new MemberDecision { Project = candidate.Id, Module = seed.Module, Reason = reason, RelatedProjects = related,
                EvidenceIds = evidence.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray() };

        private static string ClosingReason(PlanningProject seed, Dictionary<string, PlanningProject> projects,
            HashSet<string> eligible, HashSet<string> assigned, Dictionary<string,int> waiting, DirectedGraph graph)
        {
            var tests = eligible.Where(id => !assigned.Contains(id) && waiting[id] > 0 &&
                projects[id].Role == "test" && projects[id].Breadth == "dedicated" &&
                projects[id].PrimaryTargets.Contains(seed.Id)).OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault();
            if (tests != null)
            {
                var missing = graph.Before(tests).Where(id => !assigned.Contains(id));
                return $"Dedicated suite '{tests}' was waiting for {string.Join(", ", missing)}.";
            }
            return "No ready project met a grouping rule for this batch.";
        }
    }
}
