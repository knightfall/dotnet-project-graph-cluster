using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class BatchImpact
    {
        public readonly SortedSet<string> Consumers = new SortedSet<string>(StringComparer.Ordinal);
        public readonly SortedSet<string> ValidationSuites = new SortedSet<string>(StringComparer.Ordinal);
        public readonly List<AdditionalWait> AddedWaits = new List<AdditionalWait>();
    }

    internal sealed class AdditionalWait
    {
        public string Consumer, ThroughBatch;
        public bool InScope;
        public string[] Projects;
    }

    internal static class PlanImpact
    {
        public static Dictionary<string, BatchImpact> Measure(JObject snapshot, PlanGraph graph, PlanValidation validation)
        {
            var impact = validation.Waves.Keys.ToDictionary(id => id, _ => new BatchImpact(), StringComparer.Ordinal);
            var members = validation.Assignments.ToLookup(p => p.Value.Id, p => p.Key, StringComparer.Ordinal);
            var batchTopology = new DirectedGraph(impact.Keys, validation.Dependencies.Select(d => (d.PrerequisiteBatch,d.ConsumerBatch)));
            var ancestors = impact.Keys.ToDictionary(id => id, id => new HashSet<string>(
                batchTopology.Walk(new[] { id }, reverse: true).Keys.Where(key => key != id), StringComparer.Ordinal), StringComparer.Ordinal);
            DirectedGraph outsideConsumers = null;
            if (graph.Targets.Length > 0)
            {
                var projects = new HashSet<string>(graph.Graph.Nodes, StringComparer.Ordinal);
                var declarations = ((JArray)snapshot["edges"]).Where(e => (string)e["kind"] == "projectDeclaration")
                    .Select(e => (From: PlanGraph.Value(e["prerequisite"]), To: PlanGraph.Value(e["consumer"])))
                    .Where(e => projects.Contains(e.From) && projects.Contains(e.To) && !graph.Scope.Contains(e.To));
                outsideConsumers = new DirectedGraph(projects, graph.Constraints.Concat(declarations));
            }

            foreach (var consumer in graph.Graph.Nodes)
            {
                validation.Assignments.TryGetValue(consumer, out var assigned);
                var original = new HashSet<string>(graph.Graph.Walk(new[] { consumer }, reverse: true).Keys
                    .Where(id => id != consumer), StringComparer.Ordinal);
                var affecting = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prior in original)
                {
                    if (!validation.Assignments.TryGetValue(prior, out var prerequisite) || prerequisite.Id == assigned?.Id) continue;
                    impact[prerequisite.Id].Consumers.Add(consumer);
                    affecting.Add(prerequisite.Id);
                }
                var immediate = affecting.OrderBy(id => id, StringComparer.Ordinal).ToArray();
                if (assigned != null) affecting.UnionWith(ancestors[assigned.Id]);
                else
                {
                    var indirect = affecting.SelectMany(id => ancestors[id]).ToList();
                    affecting.UnionWith(indirect);
                }

                foreach (var batch in affecting.OrderBy(id => id, StringComparer.Ordinal))
                {
                    var added = members[batch].Where(id => !original.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                    if (added.Length > 0)
                    {
                        var through = immediate.Contains(batch) ? batch : immediate.FirstOrDefault(id => ancestors[id].Contains(batch));
                        impact[batch].AddedWaits.Add(new AdditionalWait { Consumer = consumer, InScope = graph.Scope.Contains(consumer),
                            ThroughBatch = through, Projects = added });
                    }
                }

                // A targeted binlog may omit a downstream project's build. Its declaration
                // still identifies a consumer, without proving a build constraint or wait.
                if (outsideConsumers != null && !graph.Scope.Contains(consumer))
                    foreach (var prior in outsideConsumers.Walk(new[] { consumer }, reverse: true).Keys)
                        if (validation.Assignments.TryGetValue(prior, out var prerequisite))
                            impact[prerequisite.Id].Consumers.Add(consumer);
            }

            foreach (var project in PlanningProject.Read(snapshot).Values.Where(p => p.Role == "test"))
            {
                if (validation.Assignments.TryGetValue(project.Id, out var suite))
                    impact[suite.Id].ValidationSuites.Add(project.Id);
                foreach (var production in project.ProductionReferences)
                    if (validation.Assignments.TryGetValue(production, out var reference))
                        impact[reference.Id].ValidationSuites.Add(project.Id);
            }
            return impact;
        }
    }
}
