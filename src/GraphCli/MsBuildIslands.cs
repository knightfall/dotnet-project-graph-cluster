using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class MsBuildIslands
    {
        private sealed class Unit
        {
            public readonly string[] Members;
            public readonly string Kind, Reason;
            public string Key => Members[0];

            public Unit(string[] members, string kind, string reason)
            {
                Members = members;
                Kind = kind;
                Reason = reason;
            }
        }

        private readonly PlanGraph graph;
        private readonly DirectedGraph full, reduced;
        private readonly Dictionary<string, PlanningProject> projects;
        private readonly Dictionary<string, int> waves, slack;
        private readonly Dictionary<string, HashSet<string>> ancestors, descendants;
        private readonly ILookup<(string From, string To), string> evidence;

        private MsBuildIslands(JObject snapshot, PlanGraph graph)
        {
            this.graph = graph;
            projects = PlanningProject.Read(snapshot);
            full = graph.SchedulableTopology();
            reduced = full.TransitiveReduction();
            waves = full.Waves();
            slack = full.Slack();
            ancestors = Reachability(reverse: true);
            descendants = Reachability(reverse: false);
            evidence = ((JArray)snapshot["edges"]).Where(e => (bool)e["hard"])
                .SelectMany(e => (e["evidenceIds"] as JArray ?? new JArray()).Values<string>()
                    .Select(id => (From: (string)e["prerequisite"], To: (string)e["consumer"], Id: id)))
                .ToLookup(e => (e.From, e.To), e => e.Id);
        }

        public static Proposal Generate(JObject snapshot, PlanGraph graph) => new MsBuildIslands(snapshot, graph).Build();

        private Dictionary<string, HashSet<string>> Reachability(bool reverse) => full.Nodes.ToDictionary(id => id,
            id => new HashSet<string>(full.Walk(new[] { id }, reverse).Keys.Where(other => other != id), StringComparer.Ordinal),
            StringComparer.Ordinal);

        private Proposal Build()
        {
            var units = Decompose(reduced.WeaklyConnectedComponents(reduced.Nodes)).ToList();
            var order = Contract(units);
            while (order.Cycles().FirstOrDefault() is string[] cycle)
            {
                // Several individually convex units can still interleave in a quotient cycle.
                // Refine one unit in the cycle and retain the other units intact.
                var unit = units.Where(u => cycle.Contains(u.Key) && u.Members.Length > 1)
                    .OrderByDescending(u => u.Members.Length).ThenBy(u => u.Key, StringComparer.Ordinal).First();
                var first = BuildOrder(unit.Members).First();
                units.Remove(unit);
                units.Add(new Unit(new[] { first }, "leaf", "Separated to preserve acyclic batch order."));
                units.AddRange(Decompose(reduced.WeaklyConnectedComponents(unit.Members.Where(id => id != first))));
                order = Contract(units);
            }

            var result = new Proposal();
            var batches = new JArray();
            var batchWaves = order.Waves();
            foreach (var unit in units.OrderBy(u => batchWaves[u.Key]).ThenByDescending(u => DownstreamCount(u.Members))
                .ThenBy(u => BuildOrder(u.Members).First(), StringComparer.Ordinal))
            {
                var id = "B" + (batches.Count + 1).ToString("D3", CultureInfo.InvariantCulture);
                batches.Add(new JObject { ["id"] = id, ["kind"] = unit.Kind, ["members"] = new JArray(BuildOrder(unit.Members)) });
                var decision = new BatchDecision { ClosingReason = unit.Reason };
                result.Decisions.Add(id, decision);
                var members = new HashSet<string>(unit.Members, StringComparer.Ordinal);
                foreach (var member in BuildOrder(unit.Members))
                {
                    var incoming = reduced.Before(member).Where(members.Contains).ToArray();
                    var outgoing = reduced.After(member).Where(members.Contains).ToArray();
                    decision.Members.Add(new MemberDecision
                    {
                        Project = member, Module = projects[member].Module,
                        Reason = FormattableString.Invariant($"Project wave {waves[member]}, slack {slack[member]}."),
                        RelatedProjects = incoming.Concat(outgoing).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
                        EvidenceIds = incoming.SelectMany(from => evidence[(from, member)])
                            .Concat(outgoing.SelectMany(to => evidence[(member, to)]))
                            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray()
                    });
                }
            }
            result.Complete(graph, batches, "islands");
            return result;
        }

        private IEnumerable<Unit> Decompose(IEnumerable<string[]> components)
        {
            var pending = new Queue<string[]>(components);
            while (pending.Count > 0)
            {
                var component = pending.Dequeue();
                if (component.Length == 1)
                {
                    yield return new Unit(component, "leaf", "Isolated Leaf. No remaining connected neighbors.");
                    continue;
                }
                var members = new HashSet<string>(component, StringComparer.Ordinal);
                if (component.Length > graph.Cap)
                {
                    var hub = component.Select(id => new
                    {
                        Id = id, In = reduced.Before(id).Count(members.Contains), Out = reduced.After(id).Count(members.Contains)
                    }).OrderByDescending(p => p.In + p.Out).ThenByDescending(p => p.Out)
                        .ThenByDescending(p => descendants[p.Id].Count).ThenBy(p => p.Id, StringComparer.Ordinal).First();
                    yield return new Unit(new[] { hub.Id }, "boundary", FormattableString.Invariant(
                        $"Boundary Hub. {hub.In} incoming and {hub.Out} outgoing essential edges in the peeled component. {descendants[hub.Id].Count} downstream projects. Slack {slack[hub.Id]}."));
                    Enqueue(SplitConvex(component.Where(id => id != hub.Id), hub.Id));
                    continue;
                }
                var intervening = component.SelectMany(id => descendants[id]).Distinct(StringComparer.Ordinal)
                    .Where(id => !members.Contains(id) && descendants[id].Overlaps(members))
                    .OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault();
                if (intervening != null)
                {
                    Enqueue(SplitConvex(component, intervening));
                    continue;
                }
                var risks = component.GroupBy(id => RiskProfile(projects[id], members), StringComparer.Ordinal).ToList();
                if (risks.Count > 1)
                {
                    Enqueue(risks.SelectMany(reduced.WeaklyConnectedComponents));
                    continue;
                }
                var internalEdges = component.Sum(id => reduced.After(id).Count(members.Contains));
                yield return new Unit(component, "island",
                    FormattableString.Invariant($"Build Island. {internalEdges} essential internal edges and a compatible phase-risk profile."));
            }

            void Enqueue(IEnumerable<string[]> pieces)
            {
                foreach (var piece in pieces) pending.Enqueue(piece);
            }
        }

        private IEnumerable<string[]> SplitConvex(IEnumerable<string> members, string hub) => members
            .GroupBy(id => ancestors[hub].Contains(id) ? -1 : descendants[hub].Contains(id) ? 1 : 0)
            .OrderBy(group => group.Key).SelectMany(reduced.WeaklyConnectedComponents);

        private string RiskProfile(PlanningProject project, HashSet<string> members)
        {
            // Only a dedicated suite can adopt a subject's risk profile.
            if (project.Role == "test" && project.Breadth == "dedicated")
            {
                var subject = project.PrimaryTargets.FirstOrDefault(id => members.Contains(id) && projects[id].IsProduction);
                if (subject != null) return string.Join("\0", projects[subject].Risks);
            }
            return string.Join("\0", project.Risks);
        }

        private IEnumerable<string> BuildOrder(IEnumerable<string> members) =>
            members.OrderBy(id => waves[id]).ThenBy(id => id, StringComparer.Ordinal);

        private int DownstreamCount(string[] members) =>
            members.SelectMany(id => descendants[id]).Except(members, StringComparer.Ordinal).Count();

        private DirectedGraph Contract(IEnumerable<Unit> units)
        {
            var assignments = units.SelectMany(u => u.Members.Select(id => (Id: id, Unit: u.Key)))
                .ToDictionary(p => p.Id, p => p.Unit, StringComparer.Ordinal);
            var edges = full.Nodes.SelectMany(from => full.After(from).Select(to => (From: assignments[from], To: assignments[to])))
                .Where(e => e.From != e.To);
            return new DirectedGraph(assignments.Values, edges);
        }
    }
}
