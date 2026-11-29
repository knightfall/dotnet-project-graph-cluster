using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class PlanValidation
    {
        public readonly List<string> Errors = new List<string>();
        public readonly Dictionary<string, BatchAssignment> Assignments = new Dictionary<string, BatchAssignment>(StringComparer.Ordinal);
        public readonly List<BatchDependency> Dependencies = new List<BatchDependency>();
        public Dictionary<string, int> Waves;
        public bool HasReview;
        public int ExitCode => Errors.Count > 0 ? 3 : HasReview ? 4 : 0;
    }

    internal sealed class BatchAssignment
    {
        public string Id;
        public int Position;
    }

    internal sealed class BatchDependency
    {
        public string PrerequisiteBatch, ConsumerBatch, PrerequisiteProject, ConsumerProject;
    }

    internal sealed class PlanGraph
    {
        public string Fingerprint, Phase;
        public int Cap;
        public HashSet<string> Scope;
        public string[] Targets;
        public Dictionary<string, string[]> Reviews;
        public List<(string From, string To)> Constraints;
        public DirectedGraph Graph;

        public DirectedGraph SchedulableTopology()
        {
            var eligible = new HashSet<string>(Scope.Where(id => !Reviews.ContainsKey(id)), StringComparer.Ordinal);
            return new DirectedGraph(eligible, Constraints.Where(e => eligible.Contains(e.From) && eligible.Contains(e.To)));
        }

        public static PlanGraph Read(JObject graph)
        {
            if (graph["policyVersion"]?.Type != JTokenType.Integer || (int)graph["policyVersion"] != 1)
                throw new InvalidDataException("Expected graph policyVersion 1.");
            var fingerprint = Value(graph["fingerprint"]);
            if (fingerprint == null || fingerprint != Contracts.Fingerprint(graph))
                throw new InvalidDataException("Graph fingerprint mismatch. Regenerate the graph snapshot.");
            var policy = graph["policy"] as JObject ?? throw new InvalidDataException("Graph has no policy object.");
            var phase = Value(policy["phase"]);
            if (phase != "format" && phase != "runtime") throw new InvalidDataException("Graph phase must be format or runtime.");
            var cap = policy["maxBatchSize"];
            if (cap?.Type != JTokenType.Integer || !int.TryParse(cap.ToString(), out var limit) || limit < 1)
                throw new InvalidDataException("Graph batch cap must be a positive integer.");

            var allIds = Set(Items(graph, "projects").Select(item => Value((item as JObject)?["id"])), "graph project");
            var scope = graph["scope"] as JObject ?? throw new InvalidDataException("Graph has no scope object.");
            var selected = Set(Items(scope, "projects").Select(Value), "scope project");
            foreach (var id in selected)
                if (!allIds.Contains(id)) throw new InvalidDataException($"Scoped project '{id}' is absent from the graph.");
            var targets = ScopeTargets(scope);
            if (targets.Any(id => !selected.Contains(id)))
                throw new InvalidDataException("Each solution target must be in the graph scope.");

            var reviews = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var records = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in Items(graph, "review"))
            {
                var row = token as JObject ?? throw new InvalidDataException("A graph review entry must be an object.");
                var id = Value(row["project"]);
                if (id == null || !allIds.Contains(id) || !records.Add(id))
                    throw new InvalidDataException($"Unknown, blank or repeated graph review project '{id}'.");
                var inScope = selected.Contains(id);
                if (row["inScope"] != null && (row["inScope"].Type != JTokenType.Boolean || (bool)row["inScope"] != inScope))
                    throw new InvalidDataException($"Review scope for '{id}' differs from graph scope.");
                var causes = Set(Items(row, "directCauseIds").Concat(Items(row, "inheritedCauseIds")).Select(Value), $"review cause for '{id}'");
                if (causes.Count == 0) throw new InvalidDataException($"Graph review project '{id}' needs at least one cause.");
                if (inScope) reviews.Add(id, causes.OrderBy(c => c, StringComparer.Ordinal).ToArray());
            }

            var edges = new HashSet<(string From, string To)>();
            foreach (var token in Items(graph, "edges"))
            {
                var edge = token as JObject ?? throw new InvalidDataException("A graph edge must be an object.");
                if (edge["hard"]?.Type != JTokenType.Boolean) throw new InvalidDataException("A graph edge must declare whether it is hard.");
                if (!(bool)edge["hard"]) continue;
                var from = Value(edge["prerequisite"]);
                var to = Value(edge["consumer"]);
                if (!allIds.Contains(from) || !allIds.Contains(to))
                    throw new InvalidDataException($"Hard edge '{from}' → '{to}' refers to an unknown graph project.");
                if (selected.Contains(to) && !selected.Contains(from))
                    throw new InvalidDataException($"Scope excludes required project '{from}' for '{to}'.");
                edges.Add((from,to));
            }
            var ordered = edges.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
            return new PlanGraph { Fingerprint = fingerprint, Phase = phase, Cap = limit, Scope = selected, Targets = targets,
                Reviews = reviews, Constraints = ordered, Graph = new DirectedGraph(allIds, ordered) };
        }

        private static string[] ScopeTargets(JObject scope)
        {
            var legacy = scope["target"];
            var target = Value(legacy);
            if (legacy != null && legacy.Type != JTokenType.Null && target == null)
                throw new InvalidDataException("Graph scope target must be a nonblank project ID.");
            var list = scope["targets"];
            var targets = list == null
                ? target == null ? Array.Empty<string>() : new[] { target }
                : Set(Items(scope, "targets").Select(Value), "solution target").OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (list != null && (targets.Length == 0 || target != null && (targets.Length != 1 || targets[0] != target)))
                throw new InvalidDataException("Graph scope targets must be nonempty and agree with any scalar target.");
            if ((Value(scope["mode"]) == "solutionTarget") != (targets.Length > 0))
                throw new InvalidDataException("Graph scope must specify targets exactly when its mode is solutionTarget.");
            return targets;
        }

        private static JArray Items(JObject doc, string key) =>
            doc[key] as JArray ?? throw new InvalidDataException($"Graph field '{key}' must be an array.");

        private static HashSet<string> Set(IEnumerable<string> ids, string subject)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
                if (id == null || !result.Add(id)) throw new InvalidDataException($"Blank or repeated {subject} ID '{id}'.");
            return result;
        }

        public static string Value(JToken token) =>
            token?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)token) ? (string)token : null;
    }

    internal static class PlanValidator
    {
        public static PlanValidation Validate(PlanGraph graph, JObject plan)
        {
            var result = new PlanValidation { HasReview = graph.Reviews.Count > 0 };
            if (PlanGraph.Value(plan["graphFingerprint"]) != graph.Fingerprint)
            {
                result.Errors.Add("Plan references a different graph fingerprint. Reopen the matching snapshot.");
                return result;
            }
            foreach (var field in new[] { "policy", "phase", "maxBatchSize", "edges", "scope" })
                if (plan.ContainsKey(field)) result.Errors.Add($"Plan field '{field}' is controlled by the graph snapshot.");
            var batches = plan["batches"] as JArray;
            var review = plan["review"] as JArray;
            if (batches == null || review == null)
            {
                result.Errors.Add("Plan must contain batches and review arrays.");
                return result;
            }

            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < batches.Count; i++)
                CheckBatch(graph, result, ids, batches[i] as JObject, i + 1);

            var reviewed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in review)
            {
                var details = row as JObject;
                var id = PlanGraph.Value(details == null ? row : details["project"]);
                if (id == null || !graph.Scope.Contains(id))
                {
                    result.Errors.Add($"Unknown or blank review project '{id}'.");
                    continue;
                }
                if (!reviewed.Add(id)) result.Errors.Add($"Review project '{id}' appears more than once.");
                if (result.Assignments.TryGetValue(id, out var assignment))
                    result.Errors.Add($"Review project '{id}' also appears in batch '{assignment.Id}'.");
                if (!graph.Reviews.TryGetValue(id, out var causes))
                    result.Errors.Add($"Project '{id}' has no review disposition in the graph.");
                else if (details != null && !MatchesCauses(details["causeIds"], causes))
                    result.Errors.Add($"Review project '{id}' must retain causes {string.Join(", ", causes)}.");
            }
            foreach (var id in graph.Scope.OrderBy(i => i, StringComparer.Ordinal))
            {
                if (graph.Reviews.TryGetValue(id, out var causes) && !reviewed.Contains(id))
                    result.Errors.Add($"Project '{id}' is missing from review. Graph causes: {string.Join(", ", causes)}.");
                else if (!result.Assignments.ContainsKey(id) && !reviewed.Contains(id))
                    result.Errors.Add($"In-scope project '{id}' is missing from the plan.");
            }

            var prerequisites = new Dictionary<(string From, string To), BatchDependency>();
            foreach (var edge in graph.Constraints)
            {
                if (!result.Assignments.TryGetValue(edge.To, out var consumer)) continue;
                if (!result.Assignments.TryGetValue(edge.From, out var producer))
                {
                    result.Errors.Add($"Batch '{consumer.Id}' assigns '{edge.To}' before unresolved prerequisite '{edge.From}'.");
                    continue;
                }
                if (producer.Id == consumer.Id)
                {
                    if (producer.Position >= consumer.Position)
                        result.Errors.Add($"Batch '{consumer.Id}' must order '{edge.From}' before '{edge.To}'.");
                    continue;
                }
                var key = (producer.Id, consumer.Id);
                if (!prerequisites.ContainsKey(key))
                    prerequisites.Add(key, new BatchDependency { PrerequisiteBatch = producer.Id, ConsumerBatch = consumer.Id,
                        PrerequisiteProject = edge.From, ConsumerProject = edge.To });
            }
            result.Dependencies.AddRange(prerequisites.Values.OrderBy(d => d.ConsumerBatch, StringComparer.Ordinal)
                .ThenBy(d => d.PrerequisiteBatch, StringComparer.Ordinal));
            var batchGraph = new DirectedGraph(ids.Keys, prerequisites.Keys);
            foreach (var cycle in batchGraph.Cycles())
            {
                var witness = batchGraph.CycleWitness(cycle);
                var edges = Enumerable.Range(1, witness.Length - 1).Select(i =>
                {
                    var edge = prerequisites[(witness[i - 1], witness[i])];
                    return $"'{edge.PrerequisiteBatch}' → '{edge.ConsumerBatch}' ({edge.PrerequisiteProject} → {edge.ConsumerProject})";
                });
                result.Errors.Add("Batch cycle: " + string.Join(", ", edges) + ".");
            }
            if (result.Errors.Count == 0) result.Waves = batchGraph.Waves();
            return result;
        }

        private static void CheckBatch(PlanGraph graph, PlanValidation result, Dictionary<string, int> ids, JObject row, int index)
        {
            var id = PlanGraph.Value(row?["id"]);
            if (id == null)
            {
                result.Errors.Add($"Batch entry {index} needs a nonblank ID.");
                return;
            }
            if (ids.TryGetValue(id, out var first))
                result.Errors.Add($"Batch entries {first} and {index} repeat ID '{id}'.");
            else ids.Add(id,index);
            if (!(row["members"] is JArray members) || members.Count == 0)
            {
                result.Errors.Add($"Batch '{id}' must have at least one member.");
                return;
            }
            if (members.Count > graph.Cap)
                result.Errors.Add($"Batch '{id}' has {members.Count} projects, above the graph cap of {graph.Cap}.");
            for (var i = 0; i < members.Count; i++)
            {
                var project = PlanGraph.Value(members[i]);
                if (project == null || !graph.Scope.Contains(project))
                {
                    result.Errors.Add($"Batch '{id}' member {i + 1} has unknown or out-of-scope project '{project}'.");
                    continue;
                }
                if (graph.Reviews.TryGetValue(project, out var causes))
                    result.Errors.Add($"Batch '{id}' assigns blocked project '{project}'. Graph causes: {string.Join(", ", causes)}.");
                if (result.Assignments.TryGetValue(project, out var prior))
                    result.Errors.Add($"Project '{project}' is assigned more than once, in '{prior.Id}' and '{id}'.");
                else result.Assignments.Add(project, new BatchAssignment { Id = id, Position = i });
            }
        }

        private static bool MatchesCauses(JToken value, string[] expected)
        {
            if (!(value is JArray causes) || causes.Count != expected.Length) return false;
            return new HashSet<string>(causes.Select(PlanGraph.Value), StringComparer.Ordinal).SetEquals(expected);
        }
    }
}
