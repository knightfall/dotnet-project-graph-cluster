using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed partial class ReportExport
    {
        private readonly JObject snapshot, plan;
        private readonly PlanGraph graph;
        private readonly PlanValidation validation;
        private readonly IReadOnlyDictionary<string, BatchDecision> decisions;
        private readonly Dictionary<string, BatchImpact> impacts;
        private readonly Dictionary<string, JToken> projectRows, evidence, contexts, batches;
        private readonly ILookup<string, BatchDependency> prerequisites;
        private IReadOnlyList<SplitSolutionFile> splitSolutions = Array.Empty<SplitSolutionFile>();
        private string Strategy => PlanGraph.Value(plan["strategy"]) == "islands" ? "islands" : "greedy";

        private ReportExport(JObject snapshot, JObject plan, PlanGraph graph, PlanValidation validation,
            IReadOnlyDictionary<string, BatchDecision> decisions)
        {
            this.snapshot = snapshot;
            this.plan = plan;
            this.graph = graph;
            this.validation = validation;
            this.decisions = decisions;
            projectRows = Index(snapshot, "projects");
            evidence = Index(snapshot, "evidence");
            contexts = Index(snapshot, "contexts");
            batches = Index(plan, "batches");
            prerequisites = validation.Dependencies.ToLookup(d => d.ConsumerBatch, StringComparer.Ordinal);
            impacts = PlanImpact.Measure(snapshot, graph, validation);
        }

        public static string NewDestination(string path)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (full == root || Directory.Exists(full) || File.Exists(full))
                throw new IOException($"Output path '{full}' already exists. Choose a new output directory.");
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static void Write(string destination, JObject snapshot, JObject plan, PlanGraph graph, PlanValidation validation,
            IReadOnlyDictionary<string, BatchDecision> decisions, JObject metadata, SolutionFilterExport.Source solution = null,
            string captureDirectory = null, SolutionFilterExport.Source splitSource = null, SolutionSplitOptions splitOptions = null)
        {
            var timer = Stopwatch.StartNew();
            var exporter = new ReportExport(snapshot, plan, graph, validation, decisions);
            var parent = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(parent);
            var staging = Path.Combine(parent, ".msbuild-graph-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var filters = solution == null ? null : SolutionFilterExport.Write(staging, destination, solution, snapshot, graph, exporter.batches);
                if (splitSource != null && splitOptions != null)
                    exporter.splitSolutions = SolutionSplitExport.Write(staging, destination, splitSource, splitOptions, snapshot, graph, validation);
                exporter.WriteFiles(staging, filters);
                if (metadata != null)
                {
                    metadata["toolVersion"] = Program.InformationalVersion;
                    metadata["strategy"] = exporter.Strategy;
                    metadata["strategyMetrics"] = exporter.StrategyMetrics();
                    using (var process = Process.GetCurrentProcess())
                        metadata["peakWorkingSetBytes"] = process.PeakWorkingSet64;
                    metadata["reportingSeconds"] = timer.Elapsed.TotalSeconds;
                    Save(staging, "run-metadata.json", metadata.ToString() + "\n");
                }
                var stagedCapture = Path.Combine(staging, "capture");
                if (captureDirectory != null) Directory.Move(captureDirectory, stagedCapture);
                try { Directory.Move(staging, destination); }
                catch
                {
                    if (captureDirectory != null) Directory.Move(stagedCapture, captureDirectory);
                    throw;
                }
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        private string BatchKind(string id)
        {
            var batch = batches[id];
            var kind = PlanGraph.Value(batch["kind"]);
            if (batch["members"].Count() == 1) return kind == "boundary" ? "boundary" : "leaf";
            return kind == "island" ? "island" : "batch";
        }

        private JObject StrategyMetrics() => new JObject
        {
            ["batches"] = batches.Count,
            ["boundaryHubs"] = batches.Keys.Count(id => BatchKind(id) == "boundary"),
            ["buildIslands"] = batches.Keys.Count(id => BatchKind(id) == "island"),
            ["multiProjectBatches"] = batches.Values.Count(batch => batch["members"].Count() > 1),
            ["isolatedLeaves"] = batches.Keys.Count(id => BatchKind(id) == "leaf"),
            ["maxBatchWave"] = validation.Waves.Count > 0 ? new JValue(validation.Waves.Values.Max()) : JValue.CreateNull(),
            ["addedWaitRows"] = impacts.Values.Sum(impact => impact.AddedWaits.Count),
            ["distinctConsumersWithAddedWaits"] = impacts.Values.SelectMany(impact => impact.AddedWaits)
                .Select(wait => wait.Consumer).Distinct(StringComparer.Ordinal).Count()
        };

        private void WriteFiles(string folder, IReadOnlyDictionary<string, string> filters)
        {
            Save(folder, "graph.json", snapshot.ToString() + "\n");
            Save(folder, "plan.json", plan.ToString() + "\n");
            Save(folder, "report.md", Markdown(filters));
            Save(folder, "batch-graph.dot", Graphviz());
            Save(folder, "report.html", Html(filters));
            Csv(folder, "projects.csv", new[] { "Project", "Name", "Module", "Disposition", "InScope", "ProjectWave", "Batch", "TestRole", "TestBreadth" },
                projectRows.OrderBy(x => x.Key, StringComparer.Ordinal).Select(p => Row(p.Key, Field(p.Value,"name"),
                    Field(p.Value,"module"), Field(p.Value,"disposition"), Boolean(graph.Scope.Contains(p.Key)),
                    Field(p.Value,"wave"), Assignment(p.Key), Field(p.Value["test"],"role"), Field(p.Value["test"],"breadth"))));
            Csv(folder, "dependencies.csv", new[] { "PrerequisiteProject", "ConsumerProject", "Kind", "Hard", "EvidenceId", "Selection",
                    "Configuration", "Platform", "TargetFramework", "EvidenceKind", "Locator", "ResolvedPath" }, DependencyRows());
            Csv(folder, "evidence.csv", new[] { "EvidenceId", "Kind", "Selection", "Consumer", "Prerequisite", "Locator", "Path", "OriginalItem",
                    "ResolvedFrom", "SourceTarget", "Parameter", "Candidates", "CopyHops", "BuildInvokesProducer" },
                evidence.OrderBy(x => x.Key, StringComparer.Ordinal).Select(p => Row(p.Key, Field(p.Value,"kind"), Field(p.Value,"selection"),
                    Field(p.Value,"consumer"), Field(p.Value,"prerequisite"), Field(p.Value,"locator"), Field(p.Value,"path"),
                    Field(p.Value,"originalItem"), Field(p.Value,"resolvedFrom"), Field(p.Value,"sourceTarget"), Field(p.Value,"parameter"),
                    Join(Values(p.Value["candidates"])), Join(Values(p.Value["copies"])), Field(p.Value,"buildInvokesProducer"))));
            Csv(folder, "batches.csv", new[] { "Batch", "BatchWave", "Position", "Project", "Reason", "EvidenceIds" },
                BatchIds.SelectMany(id => Members(id).Select((project, position) =>
                {
                    var decision = decisions != null && decisions.TryGetValue(id, out var detail) ? detail.Members[position] : null;
                    return Row(id, Number(validation.Waves[id]), Number(position + 1), project,
                        decision?.Reason ?? "Membership supplied by plan author.", Join(decision?.EvidenceIds ?? new string[0]));
                })));
            Csv(folder, "batch-dependencies.csv", new[] { "PrerequisiteBatch", "ConsumerBatch", "PrerequisiteProject", "ConsumerProject" },
                validation.Dependencies.Select(d => Row(d.PrerequisiteBatch,d.ConsumerBatch,d.PrerequisiteProject,d.ConsumerProject)));
            Csv(folder, "review.csv", new[] { "Project", "InScope", "DirectCauseIds", "InheritedCauseIds", "Witnesses" },
                Reviews.Select(r => Row(Field(r,"project"), Boolean(graph.Scope.Contains(Field(r,"project"))), Join(Values(r["directCauseIds"])),
                    Join(Values(r["inheritedCauseIds"])), Join(Entries(r,"witnesses")
                        .Select(w => Field(w,"cause") + ": " + string.Join(" → ", Values(w["path"])))))));
        }

        private IEnumerable<string[]> DependencyRows()
        {
            var included = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edge in Entries(snapshot,"edges").OrderBy(r => Field(r,"consumer"), StringComparer.Ordinal)
                .ThenBy(r => Field(r,"prerequisite"), StringComparer.Ordinal).ThenBy(r => Field(r,"kind"), StringComparer.Ordinal))
            {
                var linked = Values(edge["evidenceIds"]).OrderBy(i => i, StringComparer.Ordinal).ToList();
                foreach (var id in linked.DefaultIfEmpty(""))
                {
                    included.Add(id);
                    evidence.TryGetValue(id, out var claim);
                    yield return Dependency(Field(edge,"prerequisite"), Field(edge,"consumer"), Field(edge,"kind"), IsTrue(edge,"hard"), id, claim);
                }
            }
            foreach (var claim in evidence.Values.Where(e => Field(e,"parameter") == "ResolvedFiles")
                .OrderBy(r => Field(r,"id"), StringComparer.Ordinal))
            {
                var id = Field(claim,"id");
                if (!included.Contains(id))
                    yield return Dependency(Field(claim,"prerequisite"), Field(claim,"consumer"), Field(claim,"kind"), false, id, claim);
            }
        }

        private string[] Dependency(string from, string to, string kind, bool hard, string id, JToken claim)
        {
            var selection = Field(claim,"selection");
            contexts.TryGetValue(Field(claim,"consumerEvaluation"), out var context);
            var mapping = projectRows.TryGetValue(to, out var project) ? project["mappings"]?[selection] : null;
            return Row(from, to, kind, Boolean(hard), id, selection,
                Field(context ?? mapping,"configuration"), Field(context ?? mapping,"platform"), Field(context,"targetFramework"),
                Field(claim,"kind"), Field(claim,"locator"), Field(claim,"path"));
        }

        private string Display(string project) => projectRows.TryGetValue(project, out var row) && Field(row,"name").Length > 0 ?
            Field(row,"name") + " (" + project + ")" : project;
        private string Assignment(string project) =>
            validation.Assignments.TryGetValue(project, out var assignment) ? assignment.Id : "";
        private IEnumerable<string> BatchIds =>
            validation.Waves.OrderBy(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key);
        private IEnumerable<string> Members(string batch) => Values(batches[batch]["members"]);
        private IEnumerable<string> Needs(string batch) => prerequisites[batch].Select(d => d.PrerequisiteBatch);
        private IEnumerable<JToken> Reviews => Entries(snapshot,"review").OrderBy(r => Field(r,"project"), StringComparer.Ordinal);

        private static Dictionary<string, JToken> Index(JObject doc, string field) =>
            Entries(doc,field).ToDictionary(r => Field(r,"id"), StringComparer.Ordinal);
        private static IEnumerable<JToken> Entries(JToken doc, string field) => doc?[field] as JArray ?? new JArray();
        private static IEnumerable<string> Values(JToken token) => (token as JArray ?? new JArray()).Values<string>();
        private static string Field(JToken doc, string key) => (string)doc?[key] ?? "";
        private static bool IsTrue(JToken doc, string key) => (bool?)doc?[key] == true;
        private static string Boolean(bool value) => value ? "true" : "false";
        private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        private static string Join(IEnumerable<string> values) => string.Join(", ", values);
        private static string[] Row(params string[] values) => values;

        internal static void Csv(string folder, string name, string[] headers, IEnumerable<string[]> rows)
        {
            using (var output = new StreamWriter(Path.Combine(folder, name), false, new UTF8Encoding(false)) { NewLine = "\r\n" })
            {
                output.WriteLine(string.Join(",", headers));
                foreach (var fields in rows)
                    output.WriteLine(string.Join(",", fields.Select(value => "\"" + (value ?? "").Replace("\"","\"\"") + "\"")));
            }
        }

        internal static void Save(string folder, string name, string content) =>
            File.WriteAllText(Path.Combine(folder,name), content, new UTF8Encoding(false));
    }
}
