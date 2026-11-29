using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using static GraphCli.Tests.ReportExportTests;

namespace GraphCli.Tests
{
    [TestClass]
    public class ReportGraphvizTests
    {
        [TestMethod]
        public void RoadmapEscapesLabelsAndUsesValidatedWavesAndEssentialEdges()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-dot-" + Guid.NewGuid())).FullName;
            try
            {
                var risk = Project("b");
                risk["risks"] = new JArray(new JObject { ["kind"] = "packagesConfig" });
                var snapshot = FrontierGreedyTests.Snapshot(4,
                    new[] { Project("a", "Test \"quoted\"\\path\r\nname"), risk, Project("c"), Project("blocked") },
                    new[] { Edge("a", "b"), Edge("b", "c"), Edge("a", "c") });
                snapshot["review"] = new JArray(new JObject { ["project"] = "blocked", ["inScope"] = true,
                    ["directCauseIds"] = new JArray("missing import"), ["inheritedCauseIds"] = new JArray() });
                snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
                var first = Batch("a\n\"}; injected -> x;\"", "a");
                first["kind"] = "boundary";
                var plan = Plan(snapshot, first, Batch("b", "b"), Batch("c", "c"));
                plan["review"] = new JArray("blocked");
                File.WriteAllText(Path.Combine(root, "graph.json"), snapshot.ToString());
                File.WriteAllText(Path.Combine(root, "plan.json"), plan.ToString());
                const string validate = "validate --graph graph.json --plan plan.json --out ";
                CommandTests.Run(4, validate + "first", root);
                CommandTests.Run(4, validate + "second", root);
                var dotPath = Path.Combine(root, "first", "batch-graph.dot");
                CollectionAssert.AreEqual(File.ReadAllBytes(dotPath), File.ReadAllBytes(Path.Combine(root, "second", "batch-graph.dot")));
                var dot = File.ReadAllText(dotPath);
                StringAssert.Contains(dot, "a\\n\\\"}; injected -> x;\\\" · Test \\\"quoted\\\"\\\\path\\nname");
                StringAssert.Contains(dot, "style=\"filled,rounded,bold\"");
                StringAssert.Contains(dot, "fillcolor=\"#FFFBEB\"");
                StringAssert.Contains(dot, "cluster_review");
                var waves = PlanValidator.Validate(PlanGraph.Read(snapshot), plan).Waves.Values.Distinct().OrderBy(w => w);
                CollectionAssert.AreEqual(waves.ToArray(), Regex.Matches(dot, @"cluster_wave_(\d+) \{").Cast<Match>()
                    .Select(m => int.Parse(m.Groups[1].Value)).ToArray());
                CollectionAssert.AreEqual(new[] { "batch_0 -> batch_1", "batch_1 -> batch_2" },
                    Regex.Matches(dot, @"(?m)^  (batch_\d+ -> batch_\d+) \[color=""#EA580C"", penwidth=2\.0\];$").Cast<Match>()
                        .Select(m => m.Groups[1].Value).ToArray());

                var executable = Environment.GetEnvironmentVariable("GRAPH_TEST_DOT");
                if (!string.IsNullOrEmpty(executable))
                {
                    var output = CommandTests.RunProgram(executable, 0, @"-Tsvg first\batch-graph.dot -o roadmap.svg", root);
                    Assert.AreEqual("", output.Trim());
                    StringAssert.Contains(File.ReadAllText(Path.Combine(root, "roadmap.svg")), "<svg");
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
