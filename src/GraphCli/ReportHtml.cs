using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed partial class ReportExport
    {
        private string Html(IReadOnlyDictionary<string, string> filters)
        {
            JArray Exports(IEnumerable<SplitSolutionFile> files) => new JArray(files.Select(file => new JObject
            {
                ["format"] = file.Format, ["filename"] = file.Filename, ["command"] = file.Command
            }));
            var scheduled = graph.SchedulableTopology();
            var asap = scheduled.Waves();
            var alap = scheduled.AlapWaves();
            var tr = scheduled.TransitiveReduction();
            var essential = new HashSet<(string From, string To)>(tr.Nodes.SelectMany(from => tr.After(from).Select(to => (from, to))));
            var batchDag = BatchTopology();
            var batchReduction = batchDag.TransitiveReduction();
            var reviewIds = new HashSet<string>(graph.Reviews.Values.SelectMany(causes => causes), StringComparer.Ordinal);
            var projects = PlanningProject.Read(snapshot);
            var hardEdges = Entries(snapshot, "edges").Where(e => IsTrue(e, "hard"))
                .OrderBy(e => Field(e, "prerequisite"), StringComparer.Ordinal).ThenBy(e => Field(e, "consumer"), StringComparer.Ordinal)
                .ThenBy(e => Field(e, "kind"), StringComparer.Ordinal).ToArray();
            var causeRows = Entries(snapshot, "causes").Where(c => reviewIds.Contains(Field(c, "id")))
                .OrderBy(c => Field(c, "id"), StringComparer.Ordinal).ToArray();
            var claimIds = new HashSet<string>(hardEdges.Concat(causeRows).SelectMany(row => Values(row["evidenceIds"])),
                StringComparer.Ordinal);
            if (decisions != null)
                claimIds.UnionWith(decisions.Values.SelectMany(decision => decision.Members)
                    .SelectMany(member => member.EvidenceIds ?? Array.Empty<string>()));
            var json = new JObject
            {
                ["summary"] = new JObject
                {
                    ["phase"] = graph.Phase, ["cap"] = graph.Cap, ["strategy"] = Strategy,
                    ["mode"] = Field(snapshot["scope"], "mode"), ["entryPoint"] = Field(snapshot["scope"], "entryPoint"),
                    ["targets"] = new JArray(graph.Targets),
                    ["splitSolutions"] = Exports(splitSolutions.Where(file => file.Kind != "batch")),
                    ["coverage"] = new JObject(Entries(snapshot, "coverage").GroupBy(c => Field(c, "status"), StringComparer.Ordinal)
                        .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new JProperty(g.Key, g.Count())))
                },
                ["projects"] = new JArray(projects.Keys.OrderBy(id => id, StringComparer.Ordinal).Select(id =>
                {
                    var row = projectRows[id];
                    var project = projects[id];
                    var active = asap.TryGetValue(id, out var wave);
                    var name = Field(row, "name");
                    return new JObject
                    {
                        ["id"] = id, ["name"] = name.Length > 0 ? name : id, ["module"] = project.Module,
                        ["role"] = project.Role ?? "production", ["breadth"] = project.Breadth,
                        ["productionReferences"] = new JArray(project.ProductionReferences),
                        ["risks"] = new JArray(project.Risks), ["projectWave"] = active ? new JValue(wave) : JValue.CreateNull(),
                        ["asapWave"] = active ? new JValue(wave) : JValue.CreateNull(),
                        ["alapWave"] = active ? new JValue(alap[id]) : JValue.CreateNull(),
                        ["slack"] = active ? new JValue(alap[id] - wave) : JValue.CreateNull(),
                        ["inScope"] = graph.Scope.Contains(id), ["disposition"] = !graph.Scope.Contains(id) ? "outsideScope" :
                            graph.Reviews.ContainsKey(id) ? "review" : "schedulable"
                    };
                })),
                ["batches"] = new JArray(BatchIds.Select(id =>
                {
                    BatchDecision decision = null;
                    decisions?.TryGetValue(id, out decision);
                    var impact = impacts[id];
                    return new JObject
                    {
                        ["id"] = id, ["wave"] = validation.Waves[id], ["kind"] = BatchKind(id), ["members"] = new JArray(Members(id)),
                        ["prerequisites"] = new JArray(batchDag.Before(id)), ["trPrerequisites"] = new JArray(batchReduction.Before(id)),
                        ["grouping"] = new JArray(decision?.Members.Select(member => new JObject
                        {
                            ["project"] = member.Project, ["reason"] = member.Reason,
                            ["evidenceIds"] = new JArray(member.EvidenceIds ?? Array.Empty<string>())
                        }) ?? Enumerable.Empty<JObject>()),
                        ["closingReason"] = decision?.ClosingReason, ["validationSuites"] = new JArray(impact.ValidationSuites),
                        ["downstreamCount"] = impact.Consumers.Count,
                        ["addedWaits"] = new JArray(impact.AddedWaits.Select(wait => new JObject
                        {
                            ["consumer"] = wait.Consumer, ["projects"] = new JArray(wait.Projects),
                            ["through"] = wait.ThroughBatch, ["inScope"] = wait.InScope
                        })),
                        ["slnf"] = filters == null ? null : filters[id],
                        ["splitSolutions"] = Exports(splitSolutions.Where(file => file.Kind == "batch" && file.Id == id))
                    };
                })),
                ["edges"] = new JArray(hardEdges.Select(e =>
                    {
                        var from = Field(e, "prerequisite");
                        var to = Field(e, "consumer");
                        return new JObject
                        {
                            ["from"] = from, ["to"] = to, ["kind"] = Field(e, "kind"),
                            ["isTr"] = !asap.ContainsKey(from) || !asap.ContainsKey(to) || essential.Contains((from, to)),
                            ["evidenceIds"] = new JArray(Values(e["evidenceIds"]).OrderBy(value => value, StringComparer.Ordinal))
                        };
                    })),
                ["declaredConsumers"] = new JArray(Entries(snapshot, "edges").Where(e =>
                        graph.Targets.Length > 0 && Field(e, "kind") == "projectDeclaration" && !graph.Scope.Contains(Field(e, "consumer")))
                    .Select(e => (From: Field(e, "prerequisite"), To: Field(e, "consumer"))).Distinct()
                    .OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
                    .Select(e => new JObject { ["from"] = e.From, ["to"] = e.To })),
                ["evidence"] = new JArray(evidence.Values.Where(e => claimIds.Contains(Field(e, "id"))).OrderBy(e => Field(e, "id"), StringComparer.Ordinal)
                    .Select(e => new JObject
                    {
                        ["id"] = Field(e, "id"), ["kind"] = e["kind"], ["selection"] = e["selection"], ["locator"] = e["locator"],
                        ["path"] = e["path"], ["originalItem"] = e["originalItem"], ["resolvedFrom"] = e["resolvedFrom"], ["copies"] = e["copies"]
                    })),
                ["causes"] = new JArray(causeRows),
                ["review"] = new JArray(Reviews.Where(r => graph.Reviews.ContainsKey(Field(r, "project")))),
                ["plan"] = new JObject(plan.Properties().OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => new JProperty(property.Name, property.Name == "batches"
                        ? new JArray(BatchIds.Select(id => batches[id]))
                        : property.Name == "review" ? new JArray(ValuesByReviewProject((JArray)property.Value))
                        : property.Value.DeepClone())))
            };
            // Escape all HTML-sensitive characters before passing data to the script text node.
            var replacements = new Dictionary<string, string>
            {
                ["@@STYLE@@"] = HtmlResource("css"),
                ["@@DATA@@"] = JsonConvert.SerializeObject(json, Formatting.None,
                    new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeHtml }),
                ["@@SCRIPT@@"] = HtmlResource("model.js") + "\n" + HtmlResource("js")
            };
            return Regex.Replace(HtmlResource("html"), "@@(STYLE|DATA|SCRIPT)@@", match => replacements[match.Value]);
        }

        private static IEnumerable<JToken> ValuesByReviewProject(JArray review) =>
            review.OrderBy(row => row.Type == JTokenType.String ? (string)row : Field(row, "project"), StringComparer.Ordinal);

        private static string HtmlResource(string extension)
        {
            using (var stream = typeof(ReportExport).Assembly.GetManifestResourceStream("GraphCli.Report." + extension)
                ?? throw new InvalidOperationException("Missing embedded report resource " + extension))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd().Replace("\r\n", "\n");
        }
    }
}
