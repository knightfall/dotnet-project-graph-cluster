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
    public class ReportHtmlTests
    {
        private const string Escaped = "</ScRiPt><img src=x onerror=\"alert(1)\"> & @@SCRIPT@@";

        [DataTestMethod]
        [DataRow("solution")]
        [DataRow("solutionTarget")]
        [DataRow("project")]
        public void ReportEmbedsEscapedDataAndIsDeterministicAcrossInputOrder(string scope)
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-html-" + Guid.NewGuid())).FullName;
            try
            {
                var shortcut = Edge("a", "c");
                shortcut["kind"] = "currentOutput";
                shortcut["evidenceIds"] = new JArray("origin");
                var nodes = new[] { Project("a", Escaped), Project("b"), Project("c") };
                var edges = new[] { Edge("a", "b"), Edge("b", "c"), shortcut };
                string Write(string folder, bool permuted)
                {
                    var snapshot = FrontierGreedyTests.Snapshot(4, permuted ? nodes.Reverse() : nodes, permuted ? edges.Reverse() : edges);
                    snapshot["scope"]["mode"] = scope;
                    if (scope == "solutionTarget") snapshot["scope"]["target"] = "c";
                    snapshot["evidence"] = new JArray(new JObject { ["id"] = "origin", ["locator"] = Escaped,
                        ["copies"] = new JArray("from", "to") });
                    snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
                    var batches = new[] { Batch(Escaped, "a"), Batch("two", "b"), Batch("three", "c") };
                    File.WriteAllText(Path.Combine(root, "graph.json"), snapshot.ToString());
                    File.WriteAllText(Path.Combine(root, "plan.json"), Plan(snapshot, permuted ? batches.Reverse().ToArray() : batches).ToString());
                    CommandTests.Run(0, "validate --graph graph.json --plan plan.json --out " + folder, root);
                    return Path.Combine(root, folder, "report.html");
                }
                var first = Write("first", false);
                var second = Write("second", true);
                CollectionAssert.AreEqual(File.ReadAllBytes(first), File.ReadAllBytes(second));
                var html = File.ReadAllText(first);
                Assert.IsFalse(Regex.IsMatch(html, @"<(script|link|img|iframe)\b[^>]*(href|src)\s*=", RegexOptions.IgnoreCase));
                Assert.IsFalse(html.Contains("<img"));
                Assert.IsFalse(html.Contains(Escaped));
                var data = Payload(html);
                Assert.AreEqual(scope, (string)data["summary"]["mode"]);
                Assert.AreEqual(Escaped, (string)data["projects"].First()["name"]);
                Assert.AreEqual(Escaped, (string)data["batches"].First()["id"]);
                Assert.AreEqual(Escaped, (string)data["evidence"].Single()["locator"]);
                Assert.AreEqual(Escaped, (string)data["plan"]["batches"].First()["id"]);
                Assert.IsFalse((bool)data["edges"].Single(edge => (string)edge["kind"] == "currentOutput")["isTr"]);
                Assert.AreEqual(0, (int)data["projects"].Last()["slack"]);
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void AllReviewReportRetainsAnEditableEmptyPlanAndCauseEvidence()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-html-review-" + Guid.NewGuid())).FullName;
            try
            {
                var graph = FrontierGreedyTests.Snapshot(4, new[] { Project("blocked") }, Array.Empty<JObject>());
                graph["causes"] = new JArray(new JObject { ["id"] = "missing", ["kind"] = "expectedMissing" });
                graph["review"] = new JArray(new JObject { ["project"] = "blocked", ["directCauseIds"] = new JArray("missing"),
                    ["inheritedCauseIds"] = new JArray() });
                graph["fingerprint"] = Contracts.Fingerprint(graph);
                var plan = Plan(graph);
                plan["review"] = new JArray("blocked");
                File.WriteAllText(Path.Combine(root, "graph.json"), graph.ToString());
                File.WriteAllText(Path.Combine(root, "plan.json"), plan.ToString());
                CommandTests.Run(4, "validate --graph graph.json --plan plan.json --out output", root);
                var data = Payload(File.ReadAllText(Path.Combine(root, "output", "report.html")));
                Assert.AreEqual(0, data["batches"].Count());
                Assert.AreEqual("blocked", (string)data["plan"]["review"].Single());
                Assert.AreEqual("expectedMissing", (string)data["causes"].Single()["kind"]);
                Assert.AreEqual("review", (string)data["projects"].Single()["disposition"]);
            }
            finally { Directory.Delete(root, true); }
        }

        private static JObject Payload(string html)
        {
            var match = Regex.Match(html, @"<script id=""msbuild-graph-data"" type=""application/json"">(.*?)</script>", RegexOptions.Singleline);
            Assert.IsTrue(match.Success);
            return JObject.Parse(match.Groups[1].Value);
        }
    }
}
