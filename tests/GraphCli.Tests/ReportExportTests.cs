using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class ReportExportTests
    {
        [TestMethod]
        public void EditedBatchIdsSurviveTwoExportsAndFailedCycleDoesNotOverwriteThem()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "plan-export-" + Guid.NewGuid()));
            try
            {
                var a = Project("a", "Billing | \"core\",\nline two");
                var graph = FrontierGreedyTests.Snapshot(3, new[] { a, Project("b"), Project("c") },
                    new[] { Edge("a","b"), Edge("b","c") });
                var graphPath = Path.Combine(root.FullName,"graph.json");
                var editPath = Path.Combine(root.FullName,"edited.json");
                var first = Path.Combine(root.FullName,"first");
                var second = Path.Combine(root.FullName,"second");
                File.WriteAllText(graphPath,graph.ToString());
                File.WriteAllText(editPath, Plan(graph, Batch("billing-core","a"), Batch("billing-followup","b","c")).ToString());
                CommandTests.Run(0, $"validate --graph \"{graphPath}\" --plan \"{editPath}\" --out \"{first}\"");

                var exported = Path.Combine(first,"plan.json");
                CommandTests.Run(0, $"validate --graph \"{graphPath}\" --plan \"{exported}\" --out \"{second}\"");
                var before = File.ReadAllText(exported);
                Assert.AreEqual(before, File.ReadAllText(Path.Combine(second,"plan.json")));
                CollectionAssert.AreEqual(new[] { "billing-core", "billing-followup" },
                    JObject.Parse(before)["batches"].Select(b => (string)b["id"]).ToArray());
                var summaries = File.ReadAllText(Path.Combine(second,"report.md"));
                StringAssert.Contains(summaries, "| billing-followup | 1 |");
                StringAssert.Contains(summaries, "Billing \\| \"core\",<br>line two");
                StringAssert.Contains(File.ReadAllText(Path.Combine(second,"projects.csv")), "\"Billing | \"\"core\"\",\nline two\"");
                StringAssert.Contains(File.ReadAllText(Path.Combine(second,"batch-dependencies.csv")), "\"billing-core\",\"billing-followup\"");

                File.WriteAllText(editPath, Plan(graph, Batch("billing-core","a","c"), Batch("billing-followup","b")).ToString());
                StringAssert.Contains(CommandTests.Run(3, $"validate --graph \"{graphPath}\" --plan \"{editPath}\" --out \"{first}\""),
                    "Batch cycle");
                Assert.AreEqual(before,File.ReadAllText(exported));
                File.WriteAllText(editPath, before);
                StringAssert.Contains(CommandTests.Run(2, $"validate --graph \"{graphPath}\" --plan \"{editPath}\" --out \"{graphPath}\""),
                    "already exists");
                Assert.AreEqual((string)graph["fingerprint"], (string)JObject.Parse(File.ReadAllText(graphPath))["fingerprint"]);
            }
            finally { root.Delete(true); }
        }

        [TestMethod]
        public void MarkdownAndCsvPreserveOverlappingCausesOncePerProject()
        {
            var inventory = new InventoryData { Mode = "solution", EntryPoint = "input.sln" };
            foreach (var name in new[] { "a","b","c","d","e" })
            {
                var id = name + ".csproj";
                var project = new InventoryProject { Id = id, Name = name, SolutionMember = true };
                project.Mappings.Add("release", new SelectionMapping { Selected = true, Configuration = "Release" });
                inventory.ById.Add(id,project);
            }
            Observation Hard(string from, string to) => new Observation { Prerequisite = from + ".csproj", Consumer = to + ".csproj",
                Selection = "release", Kind = "projectBuild", RequiresBuild = true, Locator = "hand-authored constraint" };
            var report = new EvidenceReport();
            report.Observations.AddRange(new[] { Hard("a","b"), Hard("a","c"), Hard("b","d"), Hard("c","d"), Hard("e","d") });
            report.Coverage.Add(new Coverage { Project = "a.csproj", Selection = "release", Status = "expectedMissing" });
            report.Coverage.Add(new Coverage { Project = "e.csproj", Selection = "release", Status = "failed" });
            var graph = SchedulingGraph.Create(inventory,report,null,"format",4);
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "plan-review-" + Guid.NewGuid()));
            try
            {
                var graphPath = Path.Combine(root.FullName,"graph.json");
                var planPath = Path.Combine(root.FullName,"plan.json");
                var destination = Path.Combine(root.FullName,"out");
                var proposal = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
                File.WriteAllText(graphPath,graph.ToString());
                File.WriteAllText(planPath,proposal.Plan.ToString());
                CommandTests.Run(4,$"validate --graph \"{graphPath}\" --plan \"{planPath}\" --out \"{destination}\"");
                var markdown = File.ReadAllText(Path.Combine(destination,"report.md"));
                var first = markdown.IndexOf("blocks 3 downstream projects",StringComparison.Ordinal);
                var second = markdown.IndexOf("blocks 1 downstream project",StringComparison.Ordinal);
                Assert.IsTrue(first > 0 && second > first);
                var row = File.ReadAllLines(Path.Combine(destination,"review.csv")).Single(line => line.StartsWith("\"d.csproj\","));
                foreach (var cause in graph["causes"]) StringAssert.Contains(row,(string)cause["id"]);
            }
            finally { root.Delete(true); }
        }

        internal static JObject Project(string id, string name = null) => new JObject { ["id"] = id, ["name"] = name ?? id };
        internal static JObject Edge(string from, string to) =>
            new JObject { ["prerequisite"] = from, ["consumer"] = to, ["hard"] = true };
        internal static JObject Batch(string id, params string[] members) =>
            new JObject { ["id"] = id, ["members"] = new JArray(members) };
        internal static JObject Plan(JObject graph, params JObject[] batches) => new JObject
        {
            ["kind"] = "plan", ["schemaVersion"] = 1, ["graphFingerprint"] = graph["fingerprint"].DeepClone(),
            ["batches"] = new JArray(batches), ["review"] = new JArray()
        };
    }
}
