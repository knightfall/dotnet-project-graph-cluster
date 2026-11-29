using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class AgreementResult
    {
        public readonly List<string> CompatibleChanges = new List<string>();
        public readonly List<string> Review = new List<string>();
        public readonly List<string> Violations = new List<string>();
        public int ExitCode => Violations.Count > 0 ? 3 : Review.Count > 0 ? 4 : 0;
    }

    internal static class AgreedPlanCheck
    {
        private sealed class Constraint
        {
            public string Prerequisite, Consumer, Context;
            public readonly SortedSet<string> Evidence = new SortedSet<string>(StringComparer.Ordinal);
        }

        public static AgreementResult Compare(JObject accepted, PlanGraph baseline, PlanValidation schedule,
            JObject proposed, PlanGraph candidate)
        {
            var result = new AgreementResult();
            if (baseline.Phase != candidate.Phase || baseline.Cap != candidate.Cap ||
                !SameScopeDefinition(accepted, proposed, baseline, candidate))
                result.Review.Add("The candidate changes the agreed phase, batch cap, scope or entry point.");

            CompareIds("inventory", baseline.Graph.Nodes, candidate.Graph.Nodes, result);
            var sharedIds = new HashSet<string>(baseline.Graph.Nodes.Intersect(candidate.Graph.Nodes, StringComparer.Ordinal), StringComparer.Ordinal);
            CompareIds("scope", baseline.Scope.Where(sharedIds.Contains), candidate.Scope.Where(sharedIds.Contains), result);
            foreach (var item in candidate.Reviews.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                if (!baseline.Reviews.TryGetValue(item.Key, out var prior))
                    result.Review.Add($"Project '{item.Key}' is newly blocked. Causes: {string.Join(", ", item.Value)}.");
                else if (item.Value.Except(prior, StringComparer.Ordinal).Any())
                    result.Review.Add($"Project '{item.Key}' has new review causes: {string.Join(", ", item.Value.Except(prior, StringComparer.Ordinal))}.");
            }
            CompareCoverage(accepted, proposed, result);
            CompareRisks(accepted, proposed, candidate.Scope, result);

            var before = Constraints(accepted);
            var after = Constraints(proposed);
            foreach (var missing in before.Keys.Except(after.Keys).OrderBy(k => k.To, StringComparer.Ordinal)
                .ThenBy(k => k.From, StringComparer.Ordinal).ThenBy(k => k.Context, StringComparer.Ordinal))
                result.CompatibleChanges.Add(Describe(before[missing]) + " was removed. The accepted order can still satisfy this pair.");

            var topology = new DirectedGraph(schedule.Waves.Keys, schedule.Dependencies.Select(d => (d.PrerequisiteBatch, d.ConsumerBatch)));
            var closure = topology.Nodes.ToDictionary(id => id, id => topology.Walk(new[] { id }, reverse: true), StringComparer.Ordinal);
            var added = after.Keys.Except(before.Keys).OrderBy(k => k.To, StringComparer.Ordinal)
                .ThenBy(k => k.From, StringComparer.Ordinal).ThenBy(k => k.Context, StringComparer.Ordinal)
                .Select(key => after[key]).ToList();
            var cycleEdges = ReportBatchCycles(added, schedule, result);
            foreach (var edge in added)
                EvaluateAdded(edge, schedule, closure, cycleEdges, baseline, result);
            return result;
        }

        private static HashSet<(string From, string To)> ReportBatchCycles(
            List<Constraint> added, PlanValidation schedule, AgreementResult result)
        {
            var introduced = new Dictionary<(string From, string To), Constraint>();
            foreach (var edge in added)
            {
                if (schedule.Assignments.TryGetValue(edge.Prerequisite, out var from) &&
                    schedule.Assignments.TryGetValue(edge.Consumer, out var to) && from.Id != to.Id)
                {
                    var pair = (from.Id, to.Id);
                    if (!introduced.ContainsKey(pair)) introduced.Add(pair, edge);
                }
            }

            var affected = new HashSet<(string From, string To)>();
            if (introduced.Count == 0) return affected;
            var accepted = schedule.Dependencies.ToDictionary(d => (d.PrerequisiteBatch, d.ConsumerBatch));
            var combined = new DirectedGraph(schedule.Waves.Keys, accepted.Keys.Concat(introduced.Keys));
            foreach (var component in combined.Cycles())
            {
                var members = new HashSet<string>(component, StringComparer.Ordinal);
                affected.UnionWith(introduced.Keys.Where(pair => members.Contains(pair.From) && members.Contains(pair.To)));
                var witness = combined.CycleWitness(component);
                var evidence = new List<string>();
                for (var i = 1; i < witness.Length; i++)
                {
                    var pair = (witness[i - 1], witness[i]);
                    if (introduced.TryGetValue(pair, out var edge))
                        evidence.Add(Describe(edge));
                    else
                    {
                        var dependency = accepted[pair];
                        evidence.Add($"Accepted prerequisite '{dependency.PrerequisiteProject}' → '{dependency.ConsumerProject}'.");
                    }
                }
                result.Violations.Add($"Candidate constraints form a batch cycle: {string.Join(" → ", witness.Select(id => $"'{id}'"))}. " +
                    string.Join(" ", evidence));
            }
            return affected;
        }

        private static void EvaluateAdded(Constraint edge, PlanValidation schedule,
            Dictionary<string, Dictionary<string, string>> closure, HashSet<(string From, string To)> cycleEdges,
            PlanGraph baseline, AgreementResult result)
        {
            var description = Describe(edge);
            if (!baseline.Scope.Contains(edge.Consumer))
            {
                result.CompatibleChanges.Add(description + " affects a consumer outside the accepted scope.");
                return;
            }
            if (!schedule.Assignments.TryGetValue(edge.Consumer, out var to) ||
                !schedule.Assignments.TryGetValue(edge.Prerequisite, out var from))
            {
                result.Review.Add(description + " has a required endpoint without an accepted batch assignment.");
                return;
            }
            if (cycleEdges.Contains((from.Id, to.Id))) return;
            var batches = $" Accepted batches '{from.Id}' → '{to.Id}'.";
            if (from.Id == to.Id)
            {
                if (from.Position >= to.Position)
                    result.Violations.Add(description + batches + " The prerequisite follows its consumer inside the batch.");
                else result.CompatibleChanges.Add(description + batches + " Existing member order satisfies the new constraint.");
            }
            else if (closure[to.Id].ContainsKey(from.Id))
                result.CompatibleChanges.Add(description + batches + " Existing prerequisite closure satisfies the new constraint.");
            else if (closure[from.Id].ContainsKey(to.Id) || schedule.Waves[from.Id] > schedule.Waves[to.Id])
                result.Violations.Add(description + batches + " The prerequisite is in a later accepted batch.");
            else
                result.Review.Add(description + batches + " The new prerequisite removes agreed parallelism.");
        }

        private static void CompareRisks(JObject accepted, JObject candidate, HashSet<string> scope, AgreementResult result)
        {
            var baseline = Index(accepted, "projects");
            var evidence = Index(candidate, "evidence");
            foreach (var project in Data(candidate, "projects").OrderBy(p => (string)p["id"], StringComparer.Ordinal))
            {
                var id = (string)project["id"];
                if (!scope.Contains(id)) continue;
                baseline.TryGetValue(id, out var prior);
                var known = new HashSet<string>(Data(prior, "risks").Select(r => (string)r["kind"]), StringComparer.Ordinal);
                var newRisks = Data(project, "risks").GroupBy(r => (string)r["kind"], StringComparer.Ordinal)
                    .Where(group => !string.IsNullOrEmpty(group.Key) && !known.Contains(group.Key))
                    .OrderBy(group => group.Key, StringComparer.Ordinal);
                foreach (var risk in newRisks)
                {
                    var origins = risk.Select(r => (string)r["evidenceId"]).Where(reference => !string.IsNullOrEmpty(reference))
                        .Distinct(StringComparer.Ordinal).OrderBy(reference => reference, StringComparer.Ordinal)
                        .Select(reference => DescribeEvidence(evidence, reference));
                    var sources = string.Join(", ", origins);
                    var suffix = sources.Length == 0 ? "" : $" Evidence: {sources}.";
                    result.Review.Add($"Project '{id}' has a new phase risk '{risk.Key}'.{suffix}");
                }
            }
        }

        private static string Describe(Constraint edge) =>
            $"Constraint '{edge.Prerequisite}' → '{edge.Consumer}' in {edge.Context}. Evidence: " +
            (edge.Evidence.Count == 0 ? "hard edge in graph." : string.Join(", ", edge.Evidence) + ".");

        private static bool SameScopeDefinition(JObject accepted, JObject proposed, PlanGraph baseline, PlanGraph candidate)
        {
            foreach (var descriptor in new[] { "mode", "entryPoint" })
                if ((string)accepted["scope"][descriptor] != (string)proposed["scope"][descriptor]) return false;
            return baseline.Targets.SequenceEqual(candidate.Targets, StringComparer.Ordinal);
        }

        private static void CompareIds(string area, IEnumerable<string> accepted, IEnumerable<string> candidate, AgreementResult result)
        {
            var before = new HashSet<string>(accepted, StringComparer.Ordinal);
            var after = new HashSet<string>(candidate, StringComparer.Ordinal);
            foreach (var id in after.Except(before).OrderBy(x => x, StringComparer.Ordinal))
                result.Review.Add($"Project '{id}' was added to the {area}. Accept an updated baseline or identity mapping.");
            foreach (var id in before.Except(after).OrderBy(x => x, StringComparer.Ordinal))
                result.Review.Add($"Project '{id}' was removed from the {area}. Accept an updated baseline or identity mapping.");
        }

        private static void CompareCoverage(JObject accepted, JObject candidate, AgreementResult result)
        {
            var before = Coverage(accepted);
            var after = Coverage(candidate);
            foreach (var old in before.OrderBy(p => p.Key.Project, StringComparer.Ordinal).ThenBy(p => p.Key.Context, StringComparer.Ordinal))
            {
                var (project, context) = old.Key;
                if (!after.TryGetValue(old.Key, out var status))
                {
                    result.Review.Add($"Project '{project}' lost capture coverage for {context} (was {old.Value}).");
                    continue;
                }
                if (old.Value == status) continue;
                if (status == "observed")
                    result.CompatibleChanges.Add($"Project '{project}' gained observed build coverage for {context}.");
                else result.Review.Add($"Project '{project}' changed coverage for {context} from {old.Value} to {status}.");
            }
            foreach (var added in after.Keys.Except(before.Keys).OrderBy(c => c.Project, StringComparer.Ordinal).ThenBy(c => c.Context, StringComparer.Ordinal))
                result.Review.Add($"Project '{added.Project}' has a new evaluation or capture context {added.Context} ({after[added]}).");
        }

        private static Dictionary<(string Project, string Context), string> Coverage(JObject graph)
        {
            var contexts = Index(graph, "contexts");
            var scope = new HashSet<string>(Data(graph["scope"],"projects").Values<string>(), StringComparer.Ordinal);
            return Data(graph,"coverage").Where(c => scope.Contains((string)c["project"]))
                .GroupBy(c => (Project: (string)c["project"], Context: Context(contexts,(string)c["selection"],(string)c["evaluation"])))
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(c => (string)c["status"])
                    .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)));
        }

        private static Dictionary<(string From, string To, string Context), Constraint> Constraints(JObject graph)
        {
            var all = new Dictionary<(string From, string To, string Context), Constraint>();
            var evidence = Index(graph,"evidence");
            var contexts = Index(graph,"contexts");
            foreach (var edge in Data(graph,"edges").Where(e => (bool?)e["hard"] == true))
            {
                var from = (string)edge["prerequisite"];
                var to = (string)edge["consumer"];
                foreach (var id in Data(edge,"evidenceIds").Values<string>().DefaultIfEmpty(""))
                {
                    evidence.TryGetValue(id, out var claim);
                    var selection = (string)claim?["selection"];
                    var consumer = (string)(claim?["consumerEvaluation"] ?? claim?["context"]);
                    var consumerContext = Context(contexts, selection, consumer);
                    var producer = (string)claim?["producerEvaluation"];
                    var context = producer == null ? consumerContext : consumerContext + " / prerequisite " + Context(contexts, selection, producer);
                    var key = (from,to,context);
                    if (!all.TryGetValue(key, out var constraint))
                    {
                        var label = Context(contexts, selection, consumer, includeProperties: false);
                        if (producer != null) label += " / prerequisite " + Context(contexts, selection, producer, includeProperties: false);
                        constraint = new Constraint { Prerequisite = from, Consumer = to, Context = label };
                        all.Add(key, constraint);
                    }
                    if (id.Length > 0) constraint.Evidence.Add(DescribeEvidence(evidence, id));
                }
            }
            return all;
        }

        private static string DescribeEvidence(Dictionary<string, JToken> evidence, string id)
        {
            evidence.TryGetValue(id, out var claim);
            return (id + " " + (string)claim?["locator"]).TrimEnd();
        }

        private static string Context(Dictionary<string, JToken> contexts, string selection, string id, bool includeProperties = true)
        {
            if (id == null || !contexts.TryGetValue(id, out var value)) return selection ?? id ?? "the graph context";
            var propertyValues = value["globalProperties"] as JObject;
            var globals = !includeProperties || propertyValues == null ? "" : new JObject(propertyValues.Properties().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new JProperty(p.Name, p.Value.DeepClone()))).ToString(Formatting.None);
            var framework = (string)value["targetFramework"];
            return ((string)value["selection"] ?? selection ?? "context") + $" ({value["configuration"]}|{value["platform"]}" +
                (string.IsNullOrEmpty(framework) ? "" : $"|{framework}") + ")" + (globals.Length > 0 ? " " + globals : "");
        }

        private static Dictionary<string,JToken> Index(JToken doc, string property) =>
            Data(doc,property).ToDictionary(row => (string)row["id"], StringComparer.Ordinal);

        private static JArray Data(JToken doc, string property) => doc?[property] as JArray ?? new JArray();
    }
}
