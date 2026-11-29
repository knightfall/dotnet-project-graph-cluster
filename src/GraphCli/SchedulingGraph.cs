using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class SchedulingGraph
    {
        private readonly InventoryData inventory;
        private readonly EvidenceReport report;
        private readonly string phase;
        private readonly List<Constraint> constraints;
        private readonly DirectedGraph all;
        private readonly SortedDictionary<string, JObject> evidence = new SortedDictionary<string, JObject>(StringComparer.Ordinal);
        private readonly SortedDictionary<string, Cause> causes = new SortedDictionary<string, Cause>(StringComparer.Ordinal);

        private SchedulingGraph(InventoryData inventory, EvidenceReport report, string phase)
        {
            this.inventory = inventory;
            this.report = report;
            this.phase = phase;
            constraints = report.Observations.Where(o => o.Prerequisite != null && (o.RequiresBuild || phase == "runtime" && o.BinaryCompatibility)
                    && inventory.ById.ContainsKey(o.Prerequisite) && inventory.ById.ContainsKey(o.Consumer))
                .Select(o => new Constraint { Source = o, Evidence = Record(o) }).ToList();
            all = new DirectedGraph(inventory.ById.Keys, constraints.Select(c => (c.Source.Prerequisite, c.Source.Consumer)));
        }

        public static JObject Create(InventoryData inventory, EvidenceReport report, IReadOnlyList<string> targets, string phase, int cap)
        {
            if (phase != "runtime" && phase != "format") throw new ArgumentException("Use --phase runtime or format.");
            if (cap < 1) throw new ArgumentException("--max-batch-size requires a positive integer.");
            return new SchedulingGraph(inventory, report, phase)
                .Build(Unique(targets ?? System.Array.Empty<string>()).ToArray(), cap);
        }

        private JObject Build(string[] targets, int cap)
        {
            foreach (var target in targets)
                if (!inventory.ById.ContainsKey(target)) throw new ArgumentException($"Unknown target '{target}'.");
            var selected = inventory.Projects.Where(p => p.Mappings.Values.Any(m => m.Selected)).Select(p => p.Id);
            var roots = targets.Length > 0 ? targets : inventory.Mode == "project" ? new[] { inventory.EntryPoint } : selected;
            var scope = new HashSet<string>(all.Walk(roots, reverse: true).Keys, StringComparer.Ordinal);
            IdentifyCycles();
            IdentifyEvidenceGaps(targets.Length > 0 ? scope : null);
            foreach (var target in targets)
                if (!report.Coverage.Any(c => c.Project == target && c.Status != "intentionallyExcluded"))
                    AddGap("expectedMissing", target, null, "The requested target has no applicable capture coverage.", null);
            var members = all.Nodes.ToDictionary(id => id, _ => new List<ReviewLink>(), StringComparer.Ordinal);
            var rootRows = new JArray();
            foreach (var cause in causes.Values)
            {
                var parents = all.Walk(cause.Projects);
                foreach (var id in parents.Keys)
                {
                    members[id].Add(new ReviewLink { Cause = cause.Id, Direct = cause.Projects.Contains(id),
                        Path = DirectedGraph.PathTo(parents, id) });
                }
                var downstream = parents.Keys.Count(id => scope.Contains(id) && !cause.Projects.Contains(id));
                rootRows.Add(new JObject
                {
                    ["id"] = cause.Id, ["kind"] = cause.Kind, ["projects"] = Array(cause.Projects),
                    ["selections"] = Array(cause.Selections), ["evidenceIds"] = Array(cause.Evidence),
                    ["witness"] = Array(cause.Witness), ["witnessEdges"] = cause.WitnessEdges,
                    ["downstreamCount"] = downstream, ["detail"] = cause.Detail
                });
            }

            var schedulable = new HashSet<string>(scope.Where(id => members[id].Count == 0), StringComparer.Ordinal);
            var active = new DirectedGraph(schedulable, constraints.Where(c => schedulable.Contains(c.Source.Prerequisite) &&
                schedulable.Contains(c.Source.Consumer)).Select(c => (c.Source.Prerequisite, c.Source.Consumer)));
            var waves = active.Waves();
            var projects = new JArray();
            var reviews = new JArray();
            var contexts = new JArray();
            var roles = inventory.Projects.ToDictionary(p => p.Id, ProjectClassification.Role, StringComparer.Ordinal);
            var modules = ProjectClassification.ResolveModules(inventory.Projects, roles);
            var declarationRows = report.Observations.Where(o => o.Kind == "projectDeclaration").ToList();
            var declarations = declarationRows.ToLookup(o => o.Consumer, StringComparer.Ordinal);
            var compileGraphs = BuildCompileGraphs(declarationRows);
            foreach (var project in inventory.Projects)
            {
                var id = project.Id;
                var inScope = scope.Contains(id);
                var review = members[id];
                var risks = RiskRows(project);
                var test = ClassifySuite(id, roles, modules, declarations, compileGraphs);
                var disposition = inScope ? (review.Count == 0 ? "schedulable" : "review") :
                    project.Mappings.Count > 0 && project.Mappings.Values.All(m => !m.Selected) && !project.Traversed
                        ? "intentionallyExcluded" : "outsideScope";
                var evaluations = new JArray(project.Evaluations.Select(e => new JObject
                {
                    ["id"] = e.Id, ["selection"] = e.Selection, ["configuration"] = e.Configuration, ["platform"] = e.Platform,
                    ["targetFramework"] = e.Framework, ["outer"] = e.Outer, ["globalProperties"] = PortableProperties(e.GlobalProperties)
                }));
                foreach (var evaluation in evaluations) contexts.Add(evaluation.DeepClone());

                projects.Add(new JObject
                {
                    ["id"] = id, ["name"] = project.Name, ["module"] = modules[id], ["solutionFolder"] = project.SolutionFolder,
                    ["solutionMember"] = project.SolutionMember, ["traversed"] = project.Traversed,
                    ["contexts"] = Array(project.Evaluations.Select(e => e.Id)), ["disposition"] = disposition,
                    ["wave"] = waves.TryGetValue(id, out var wave) ? new JValue(wave) : JValue.CreateNull(),
                    ["downstreamCount"] = schedulable.Contains(id) ? active.Walk(new[] { id }).Count - 1 : 0,
                    ["test"] = test, ["risks"] = risks, ["mappings"] = JObject.FromObject(project.Mappings,
                        JsonSerializer.Create(new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver
                            { NamingStrategy = new Newtonsoft.Json.Serialization.CamelCaseNamingStrategy() } }))
                });
                if (review.Count > 0)
                    reviews.Add(new JObject
                    {
                        ["project"] = id, ["inScope"] = inScope,
                        ["directCauseIds"] = Array(review.Where(r => r.Direct).Select(r => r.Cause)),
                        ["inheritedCauseIds"] = Array(review.Where(r => !r.Direct).Select(r => r.Cause)),
                        ["witnesses"] = new JArray(review.Select(r => new JObject { ["cause"] = r.Cause, ["path"] = Array(r.Path) }))
                    });
            }

            var edges = report.Observations.Where(o => o.Prerequisite != null && inventory.ById.ContainsKey(o.Prerequisite) &&
                inventory.ById.ContainsKey(o.Consumer))
                .GroupBy(o => new { o.Prerequisite, o.Consumer, o.Kind, Hard = o.RequiresBuild || phase == "runtime" && o.BinaryCompatibility })
                .OrderBy(g => g.Key.Prerequisite, StringComparer.Ordinal).ThenBy(g => g.Key.Consumer, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Hard)
                .Select(g => new JObject
                {
                    ["prerequisite"] = g.Key.Prerequisite, ["consumer"] = g.Key.Consumer, ["kind"] = g.Key.Kind, ["hard"] = g.Key.Hard,
                    ["evidenceIds"] = Array(Unique(g.Select(Record)))
                }).ToList();
            foreach (var observation in report.Observations) Record(observation);

            var scopeDefinition = new JObject
            {
                ["mode"] = targets.Length == 0 ? inventory.Mode : "solutionTarget",
                ["entryPoint"] = inventory.EntryPoint, ["target"] = targets.Length == 1 ? new JValue(targets[0]) : JValue.CreateNull(),
                ["consumerVisibility"] = inventory.ConsumerVisibility, ["projects"] = Array(Unique(scope))
            };
            if (targets.Length > 1) scopeDefinition["targets"] = Array(targets);
            var graph = new JObject
            {
                ["kind"] = "graph", ["schemaVersion"] = 1, ["policyVersion"] = 1,
                ["policy"] = new JObject { ["phase"] = phase, ["maxBatchSize"] = cap },
                ["scope"] = scopeDefinition,
                ["contexts"] = contexts, ["projects"] = projects, ["edges"] = new JArray(edges),
                ["evidence"] = new JArray(evidence.Values), ["review"] = reviews, ["causes"] = rootRows,
                ["coverage"] = new JArray(report.Coverage.OrderBy(c => c.Project, StringComparer.Ordinal)
                    .ThenBy(c => c.Selection, StringComparer.Ordinal).ThenBy(c => c.Evaluation, StringComparer.Ordinal)
                    .Select(c => new JObject { ["project"] = c.Project, ["selection"] = c.Selection,
                        ["evaluation"] = c.Evaluation, ["status"] = c.Status, ["solutionExcluded"] = c.SolutionExcluded }))
            };
            graph["fingerprint"] = Contracts.Fingerprint(graph);
            return graph;
        }

        private void IdentifyCycles()
        {
            var withinSelections = new HashSet<string>(StringComparer.Ordinal);
            foreach (var selection in constraints.GroupBy(c => c.Source.Selection).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var items = selection.ToList();
                var instanceNodes = new Dictionary<string, string>(StringComparer.Ordinal);
                var instanceEdges = items.Select(c =>
                {
                    var from = c.Source.ProducerEvaluation ?? c.Source.Prerequisite;
                    var to = c.Source.ConsumerEvaluation ?? c.Source.Consumer;
                    instanceNodes[from] = c.Source.Prerequisite;
                    instanceNodes[to] = c.Source.Consumer;
                    return (From: from, To: to);
                }).ToArray();
                var instances = new DirectedGraph(instanceNodes.Keys, instanceEdges);
                var intraSelection = new HashSet<string>(StringComparer.Ordinal);
                foreach (var component in instances.Cycles())
                {
                    var projects = Unique(component.Select(id => instanceNodes[id])).ToArray();
                    var witness = instances.CycleWitness(component);
                    var rows = WitnessEdges(witness, items, c => c.Source.ProducerEvaluation ?? c.Source.Prerequisite,
                        c => c.Source.ConsumerEvaluation ?? c.Source.Consumer);
                    AddCause("evaluationCycle", projects, new[] { selection.Key }, rows, witness.Select(id => instanceNodes[id]),
                        "A cycle exists among evaluated build instances.");
                    intraSelection.Add(string.Join("\n", projects));
                }

                var projected = new DirectedGraph(all.Nodes, items.Select(c => (c.Source.Prerequisite, c.Source.Consumer)));
                foreach (var component in projected.Cycles())
                {
                    var key = string.Join("\n", component);
                    withinSelections.Add(key);
                    if (intraSelection.Contains(key)) continue;
                    var witness = projected.CycleWitness(component);
                    AddCause("projectionCycle", component, new[] { selection.Key },
                        WitnessEdges(witness, items, c => c.Source.Prerequisite, c => c.Source.Consumer),
                        witness, "Project ordering becomes cyclic when build instances collapse into changeable projects.");
                }
            }

            foreach (var component in all.Cycles())
            {
                if (withinSelections.Contains(string.Join("\n", component))) continue;
                var witness = all.CycleWitness(component);
                var rows = WitnessEdges(witness, constraints, c => c.Source.Prerequisite, c => c.Source.Consumer);
                AddCause("crossConfigurationCycle", component, rows.SelectMany(r => r["selections"].Values<string>()),
                    rows, witness, "The union of selected build contexts imposes conflicting project orders.");
            }
        }

        private static JArray WitnessEdges(string[] witness, IEnumerable<Constraint> candidates,
            Func<Constraint, string> from, Func<Constraint, string> to)
        {
            return new JArray(Enumerable.Range(1, witness.Length - 1).Select(i =>
            {
                var claims = candidates.Where(c => from(c) == witness[i - 1] && to(c) == witness[i]).ToList();
                return new JObject { ["from"] = witness[i - 1], ["to"] = witness[i],
                    ["selections"] = Array(Unique(claims.Select(c => c.Source.Selection))),
                    ["evidenceIds"] = Array(Unique(claims.Select(c => c.Evidence))) };
            }));
        }

        private void IdentifyEvidenceGaps(HashSet<string> targetScope)
        {
            foreach (var record in report.Coverage.Where(c => c.Status == "failed" || c.Status == "expectedMissing"))
                AddGap(record.Status, record.Project, record.Selection, record.Status == "failed" ?
                    "A required project could not be evaluated or built." : "The capture lacks a successful compilation for a required project.",
                    record.Evaluation);
            foreach (var capture in report.Captures.Where(c => c.Status != "matched"))
            {
                // Reuse successful compilations only when the failed build's errors are
                // attributable to inventoried projects outside the requested cone.
                var outsideFailure = targetScope != null && capture.Status == "failed" && capture.ErrorProjects.Count > 0 &&
                    capture.ErrorProjects.All(project => project != null && inventory.ById.ContainsKey(project) && !targetScope.Contains(project));
                var affected = report.Coverage.Where(c => c.Selection == capture.Selection &&
                    c.Status != "intentionallyExcluded" && !(outsideFailure && c.Status == "observed" && targetScope.Contains(c.Project)))
                    .Select(c => c.Project).Where(inventory.ById.ContainsKey);
                var id = Store(new JObject { ["kind"] = "captureGap", ["selection"] = capture.Selection, ["locator"] = capture.Status });
                AddCause("captureGap", affected, new[] { capture.Selection }, new JArray(), new string[0],
                    "The selected capture was missing, failed, or disagreed with its manifest.", new[] { id });
            }
            foreach (var o in report.Observations)
            {
                if (o.Kind == "ambiguousOutput" && phase == "runtime")
                    AddCause("ambiguousOutput", new[] { o.Consumer }, new[] { o.Selection }, new JArray(), new string[0],
                        "A primary binary has unresolved in-repository producer candidates.", new[] { Record(o) });
                if (o.Prerequisite != null && inventory.ById.ContainsKey(o.Consumer) &&
                    (o.RequiresBuild || o.Kind == "projectDeclaration") && (!inventory.ById.TryGetValue(o.Prerequisite, out var p) ||
                    !p.Id.EndsWith(".csproj", StringComparison.Ordinal)))
                    AddCause("unsupportedPrerequisite", new[] { o.Consumer }, new[] { o.Selection }, new JArray(), new string[0],
                        $"Required project '{o.Prerequisite}' cannot be inventoried for this schedule.", new[] { Record(o) });
            }
        }

        private void AddGap(string kind, string project, string selection, string message, string evaluation)
        {
            if (!inventory.ById.ContainsKey(project)) return;
            var id = Store(new JObject { ["kind"] = kind, ["selection"] = selection, ["consumer"] = project,
                ["consumerEvaluation"] = evaluation, ["locator"] = "project coverage" });
            AddCause(kind, new[] { project }, new[] { selection }, new JArray(), new string[0], message, new[] { id });
        }

        private void AddCause(string kind, IEnumerable<string> projects, IEnumerable<string> selections, JArray edges,
            IEnumerable<string> witness, string detail, IEnumerable<string> related = null)
        {
            var roots = Unique(projects.Where(inventory.ById.ContainsKey)).ToArray();
            if (roots.Length == 0) return;
            var contexts = Unique(selections).ToArray();
            var ids = Unique((related ?? Enumerable.Empty<string>()).Concat(edges.SelectMany(e => e["evidenceIds"].Values<string>()))).ToArray();
            var key = kind + "|" + string.Join("|", roots) + "|" + string.Join("|", contexts) + "|" + string.Join("|", ids);
            var cause = new Cause { Id = "R-" + Digest(key), Kind = kind, Projects = roots, Selections = contexts,
                Evidence = ids, Witness = witness.ToArray(), WitnessEdges = edges, Detail = detail };
            causes[cause.Id] = cause;
        }

        private JArray RiskRows(InventoryProject project)
        {
            var risks = new JArray();
            foreach (var ev in project.Evaluations)
            foreach (var signal in ev.Signals)
            {
                var kind = ProjectClassification.Risk(signal, phase);
                if (kind == null) continue;
                var id = Store(new JObject { ["kind"] = signal.Kind, ["selection"] = ev.Selection, ["consumer"] = project.Id,
                    ["consumerEvaluation"] = ev.Id, ["locator"] = Portable(signal.Source), ["value"] = signal.Value });
                risks.Add(new JObject { ["kind"] = kind, ["evidenceId"] = id });
            }
            if (phase == "runtime")
                foreach (var gac in report.Observations.Where(o => o.Consumer == project.Id && o.Kind == "gac"))
                    risks.Add(new JObject { ["kind"] = "gac", ["evidenceId"] = Record(gac) });
            return risks;
        }

        private Dictionary<string, DirectedGraph> BuildCompileGraphs(List<Observation> declarationRows)
        {
            var graphs = new Dictionary<string, DirectedGraph>(StringComparer.Ordinal);
            foreach (var group in declarationRows.Where(o => o.Prerequisite != null &&
                inventory.ById.ContainsKey(o.Prerequisite) && inventory.ById.ContainsKey(o.Consumer))
                .GroupBy(o => o.Selection ?? "", StringComparer.Ordinal))
            {
                var nodes = new HashSet<string>(StringComparer.Ordinal);
                var edges = new List<(string From, string To)>();
                foreach (var o in group)
                {
                    var from = o.ProducerEvaluation ?? o.Prerequisite;
                    var to = o.ConsumerEvaluation ?? o.Consumer;
                    nodes.Add(from);
                    nodes.Add(to);
                    edges.Add((from, to));
                }
                graphs[group.Key] = new DirectedGraph(nodes, edges);
            }
            return graphs;
        }

        private JObject ClassifySuite(string project, Dictionary<string, string> roles, Dictionary<string, string> modules,
            ILookup<string, Observation> declarations, Dictionary<string, DirectedGraph> compileGraphs)
        {
            var id = roles[project];
            if (id != "test") return new JObject { ["role"] = id };
            var rows = declarations[project].ToList();
            var direct = Unique(rows.Select(d => d.Prerequisite)).ToList();
            var production = direct.Where(p => roles.TryGetValue(p, out var role) &&
                role != "test" && (role != "support" || inventory.Mode == "project")).ToList();
            var productionSet = new HashSet<string>(production, StringComparer.Ordinal);
            var subjectSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var contextGroup in rows.Where(r => r.Prerequisite != null && productionSet.Contains(r.Prerequisite))
                .GroupBy(r => (Selection: r.Selection ?? "", ConsumerEval: r.ConsumerEvaluation ?? "")))
            {
                compileGraphs.TryGetValue(contextGroup.Key.Selection, out var graph);
                var contextTargets = contextGroup
                    .Select(r => (Project: r.Prerequisite, Node: r.ProducerEvaluation ?? r.Prerequisite))
                    .Distinct()
                    .ToList();
                var ancestors = contextTargets.Select(t => t.Node).Distinct(StringComparer.Ordinal)
                    .ToDictionary(node => node, node => graph != null && graph.Nodes.Contains(node)
                        ? new HashSet<string>(graph.Walk(new[] { node }, reverse: true).Keys, StringComparer.Ordinal)
                        : new HashSet<string>(new[] { node }, StringComparer.Ordinal), StringComparer.Ordinal);
                foreach (var target in contextTargets)
                {
                    var covered = contextTargets.Any(other => other.Project != target.Project &&
                        ancestors[other.Node].Contains(target.Node) && !ancestors[target.Node].Contains(other.Node));
                    if (!covered) subjectSet.Add(target.Project);
                }
            }
            var subjects = Unique(subjectSet).ToList();
            var known = Unique(subjects.Where(p => modules[p] != null).Select(p => modules[p])).ToList();
            var unmoduled = subjects.Where(p => modules[p] == null).ToList();
            var unknown = production.Any(p => roles[p] == "uncertain" || roles[p] == "support") ||
                direct.Any(p => !roles.ContainsKey(p));
            var distinctGroups = known.Count + unmoduled.Count;
            var breadth = subjects.Count == 0 ? "uncertain" :
                known.Count > 1 ? "wide" :
                unknown ? "uncertain" :
                distinctGroups > 1 ? "wide" : "dedicated";
            return new JObject
            {
                ["role"] = "test", ["breadth"] = breadth, ["modules"] = Array(known),
                ["subjects"] = Array(subjects), ["productionReferences"] = Array(production),
                ["evidenceIds"] = Array(Unique(rows.Select(Record)))
            };
        }

        private string Record(Observation o)
        {
            var locator = Regex.Replace(o.Locator ?? "", @"\b\d+/\d+(?:/\d+){0,2}(?: )?", "");
            return Store(new JObject
            {
                ["kind"] = o.Kind, ["selection"] = o.Selection, ["locator"] = Portable(locator),
                ["consumer"] = o.Consumer, ["prerequisite"] = o.Prerequisite,
                ["consumerEvaluation"] = o.ConsumerEvaluation, ["producerEvaluation"] = o.ProducerEvaluation,
                ["path"] = Portable(o.Path), ["parameter"] = o.Parameter, ["originalItem"] = Portable(o.OriginalItem),
                ["resolvedFrom"] = Portable(o.ResolvedFrom), ["sourceTarget"] = o.SourceTarget,
                ["buildInvokesProducer"] = o.BuildInvokesProducer, ["candidates"] = Array(o.Candidates ?? new List<string>()),
                ["copies"] = Array((o.CopyHops ?? new List<string>()).Select(h => Regex.Replace(h, @"^\d+/\d+/\d+/\d+ ", "")))
            });
        }

        private string Store(JObject item)
        {
            var id = "E-" + Digest(item.ToString(Formatting.None));
            item["id"] = id;
            evidence[id] = item;
            return id;
        }

        private static JObject PortableProperties(SortedDictionary<string, string> values)
        {
            var properties = new JObject();
            foreach (var pair in values)
            {
                if (pair.Key.StartsWith("Solution", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.Equals("CurrentSolutionConfigurationContents", StringComparison.OrdinalIgnoreCase)) continue;
                properties[pair.Key] = pair.Key.Equals("TargetFrameworkRootPath", StringComparison.OrdinalIgnoreCase)
                    ? "{reference-assemblies}" : Portable(pair.Value);
            }
            return properties;
        }

        private static string Portable(string value)
        {
            if (string.IsNullOrEmpty(value) || !Path.IsPathRooted(value)) return value;
            var path = value.Replace('\\', '/');
            var markers = new[] { "/.nuget/packages/", "/Reference Assemblies/", "/MSBuild/", "/dotnet/sdk/" };
            foreach (var marker in markers)
            {
                var start = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (start >= 0) return "external:" + path.Substring(start + 1).ToLowerInvariant();
            }
            return "external:" + Path.GetFileName(path);
        }

        private static string Digest(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value)), 0, 12).Replace("-", "").ToLowerInvariant();
        }

        private static IEnumerable<string> Unique(IEnumerable<string> items) =>
            items.Where(i => i != null).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal);
        private static JArray Array(IEnumerable<string> items) => new JArray(items);

        private sealed class Constraint
        {
            public Observation Source;
            public string Evidence;
        }

        private sealed class Cause
        {
            public string Id, Kind, Detail;
            public string[] Projects, Selections, Evidence, Witness;
            public JArray WitnessEdges;
        }

        private sealed class ReviewLink
        {
            public string Cause;
            public bool Direct;
            public string[] Path;
        }
    }
}
