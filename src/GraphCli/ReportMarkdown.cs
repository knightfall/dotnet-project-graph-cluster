using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace GraphCli
{
    internal sealed partial class ReportExport
    {
        private static string SplitSolutionLink(SplitSolutionFile file) =>
            $"[{file.Filename}]({file.Path}) · `{file.Command}`.";

        private string Markdown(IReadOnlyDictionary<string, string> filters)
        {
            var md = new StringBuilder();
            void Line(string value = "") => md.Append(value).Append('\n');
            Line("# Migration batch plan");
            Line();
            Line($"Phase **{graph.Phase}**, cap **{graph.Cap}**, scope **{Md(Field(snapshot["scope"],"mode"))}**.");
            Line($"Input **{Md(Field(snapshot["scope"],"entryPoint"))}**. {Md(Field(snapshot["scope"],"consumerVisibility"))}");
            if (graph.Targets.Length == 1) Line($"Target **{Md(graph.Targets[0])}**.");
            if (graph.Targets.Length > 1) Line($"Targets {string.Join(", ", graph.Targets.Select(target => $"**{Md(target)}**"))}.");
            var selections = Entries(snapshot,"coverage").Select(c => Field(c,"selection"))
                .Concat(contexts.Values.Select(c => Field(c,"selection"))).Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal);
            Line($"Capture selections **{Md(Join(selections))}**.");
            Line($"**{validation.Assignments.Count}** scheduled projects in **{batches.Count}** batches. **{graph.Reviews.Count}** in-scope projects require review.");
            var metrics = StrategyMetrics();
            var maxWave = (int?)metrics["maxBatchWave"];
            Line($"Strategy **{Strategy}** · {Number((int)metrics["boundaryHubs"])} boundary hubs · {Number((int)metrics["buildIslands"])} build islands · " +
                $"{Number((int)metrics["multiProjectBatches"])} multi-project batches · {Number((int)metrics["isolatedLeaves"])} leaves · " +
                $"Max batch wave {(maxWave.HasValue ? Number(maxWave.Value) : "—")} · {Number((int)metrics["addedWaitRows"])} added waits " +
                $"across {Number((int)metrics["distinctConsumersWithAddedWaits"])} consumers.");
            Line();
            var counts = Entries(snapshot,"coverage").GroupBy(c => Field(c,"status"), StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
            foreach (var status in counts) Line($"- {Md(status.Key)} covering {status.Count()} project evaluations or exclusions.");
            Line();
            Line("Trace ordering through [batch dependencies](batch-dependencies.csv), [project dependencies](dependencies.csv) and [evidence](evidence.csv).");
            Line("View the wave roadmap in [batch-graph.dot](batch-graph.dot).");
            if (filters != null) Line("See the [solution filter index](slnf/index.csv) for batch and prerequisite counts.");
            foreach (var format in splitSolutions.Select(file => file.Format).Distinct(StringComparer.Ordinal))
                Line($"See the [{format} split solution index]({format}/index.csv) for included projects and prerequisite counts.");
            foreach (var file in splitSolutions.Where(file => file.Kind != "batch")) Line(SplitSolutionLink(file));
            Line();
            Line("## Batches");
            Line();
            Line("| Batch | Wave | Proposed change | Ordered members | Prerequisite batches | Tests to run | Known consumers |");
            Line("| --- | ---: | --- | --- | --- | --- | ---: |");
            foreach (var id in BatchIds)
                Line(Table(id, Number(validation.Waves[id]), Objective(id), Join(Members(id).Select(Display)), Join(Needs(id)),
                    impacts[id].ValidationSuites.Count == 0 ? "Coverage unknown" : Join(impacts[id].ValidationSuites.Select(Display)),
                    Number(impacts[id].Consumers.Count)));
            Line();

            foreach (var id in BatchIds)
            {
                Line("### " + Md(id));
                Line();
                if (decisions != null && decisions.TryGetValue(id, out var decision))
                {
                    foreach (var member in decision.Members)
                        Line($"- **{Md(Display(member.Project))}**. {Md(member.Reason)} {Md(Join(member.EvidenceIds ?? new string[0]))}".TrimEnd());
                    Line($"- {Md(decision.ClosingReason)}");
                }
                else Line("- The plan author supplied this membership and order.");
                if (filters != null) Line($"- [Open solution filter](slnf/{filters[id]}).");
                foreach (var file in splitSolutions.Where(file => file.Kind == "batch" && file.Id == id))
                    Line("- " + SplitSolutionLink(file));
                foreach (var dependency in prerequisites[id])
                    Line($"- Prerequisite **{Md(dependency.PrerequisiteBatch)}** from {Md(dependency.PrerequisiteProject)} → {Md(dependency.ConsumerProject)}.");
                var risks = Members(id).SelectMany(p => Entries(projectRows[p],"risks").Select(r => (Project: p, Signal: r)));
                foreach (var risk in risks.GroupBy(r => (r.Project, Kind: Field(r.Signal,"kind"))))
                    Line($"- Phase risk for {Md(Display(risk.Key.Project))}. {Md(risk.Key.Kind)} ({Md(Join(risk.Select(r => Field(r.Signal,"evidenceId"))))}).");
                Line(impacts[id].ValidationSuites.Count == 0 ? "- Test coverage is unknown from available references." :
                    "- Run suites identified by project references. " + Md(Join(impacts[id].ValidationSuites.Select(Display))) + ".");
                var consumers = impacts[id].Consumers.ToList();
                if (consumers.Count > 0)
                {
                    Line();
                    Line("<details><summary>Known downstream consumers</summary>");
                    Line();
                    foreach (var consumer in consumers) Line("- " + ConsumerName(consumer));
                    Line();
                    Line("</details>");
                    Line();
                }
                foreach (var wait in impacts[id].AddedWaits)
                    Line($"- {ConsumerName(wait.Consumer)} gains a wait for {Md(Join(wait.Projects.Select(Display)))} via {Md(wait.ThroughBatch ?? id)}.");
                Line();
            }

            Line("## Root-Cause Review Items");
            Line();
            var causes = Entries(snapshot,"causes").OrderByDescending(c => (int?)c["downstreamCount"] ?? 0)
                .ThenBy(c => Field(c,"id"), StringComparer.Ordinal).ToList();
            if (causes.Count == 0) Line("No root causes recorded.");
            else
            {
                Line("Downstream counts are per cause and can overlap.");
                Line();
                Line("| Cause | Source projects | Evidence | Effect |");
                Line("| --- | --- | --- | --- |");
                foreach (var cause in causes)
                {
                    var downstream = (int?)cause["downstreamCount"] ?? 0;
                    Line(Table(Field(cause,"id") + " " + Field(cause,"kind"), Join(Values(cause["projects"])),
                        Join(Values(cause["evidenceIds"])), $"blocks {downstream} downstream {(downstream == 1 ? "project" : "projects")}"));
                }
            }
            Line();
            Line("## Affected projects");
            Line();
            if (!Reviews.Any()) Line("No affected projects recorded.");
            else
            {
                Line("Look up the cause above and find its evidence IDs in [evidence.csv](evidence.csv).");
                Line();
                Line("| Project | Scope | Direct causes | Inherited causes |");
                Line("| --- | --- | --- | --- |");
                foreach (var review in Reviews)
                {
                    var id = Field(review,"project");
                    Line(Table(id, graph.Scope.Contains(id) ? "In scope" : "Outside scope",
                        Join(Values(review["directCauseIds"])), Join(Values(review["inheritedCauseIds"]))));
                }
            }
            return md.ToString();
        }

        private string ConsumerName(string project) => Md(Display(project)) +
            (graph.Scope.Contains(project) ? "" : " (outside this scope)");

        private string Objective(string batch)
        {
            var members = Members(batch).Select(id => projectRows[id]).ToList();
            var features = members.Select(p => Field(p,"module")).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            return features.Count == 1 && members.Count > 1 ? "Modernise " + features[0] + " projects" :
                "Modernise " + Join(members.Select(p => Display(Field(p,"id"))));
        }

        private static string Table(params string[] values) => "| " + string.Join(" | ", values.Select(Md)) + " |";

        private static string Md(string value) =>
            value.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;").Replace("\\","\\\\")
                .Replace("|","\\|").Replace(((char)96).ToString(),"\\\x60").Replace("[","\\[").Replace("]","\\]")
                .Replace("*","\\*").Replace("_","\\_").Replace("\r\n","<br>").Replace("\n","<br>").Replace("\r","<br>");
    }
}
