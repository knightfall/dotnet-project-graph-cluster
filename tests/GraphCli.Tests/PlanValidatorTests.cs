using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class PlanValidatorTests
    {
        [TestMethod]
        public void ExampleValidatesThroughTheExecutable()
        {
            StringAssert.Contains(CommandTests.Run(0, "validate --graph examples/v1/graph.json --plan examples/v1/plan.json"),
                "B001 (wave 0)");
        }

        [TestMethod]
        public void LegalChainCannotBePartitionedIntoACycle()
        {
            var graph = Chain();
            var valid = Validate(graph, Batch("whole", "a", "b", "c"));
            Assert.AreEqual(0, valid.ExitCode);
            var cycle = Validate(graph, Batch("outside", "a", "c"), Batch("middle", "b"));
            Assert.AreEqual(3, cycle.ExitCode);
            var message = cycle.Errors.Single();
            StringAssert.Contains(message, "'outside' → 'middle' (a → b)");
            StringAssert.Contains(message, "'middle' → 'outside' (b → c)");
        }

        [TestMethod]
        public void EditKeepsOpaqueIdsAndRecomputesMultiplePrerequisites()
        {
            var graph = Graph(3, new[] { "a", "b", "c" }, Edge("a","c"), Edge("b","c"));
            var result = Validate(graph, Batch("billing-core", "a"), Batch("Billing-Core", "b"), Batch(" new batch ", "c"));
            Assert.AreEqual(0, result.ExitCode);
            Assert.AreEqual(0, result.Waves["billing-core"]);
            Assert.AreEqual(0, result.Waves["Billing-Core"]);
            Assert.AreEqual(1, result.Waves[" new batch "]);
            CollectionAssert.AreEquivalent(new[] { "billing-core", "Billing-Core" }, result.Dependencies
                .Where(d => d.ConsumerBatch == " new batch ").Select(d => d.PrerequisiteBatch).ToArray());
        }

        [TestMethod]
        public void InvalidAssignmentsIdentifyTheAffectedProjectsAndBatches()
        {
            var graph = Graph(2, new[] { "a", "b", "c" }, Edge("a","b"));
            var result = Validate(graph, Batch("core", "b", "a", "unknown"), Batch("duplicate", "a"),
                Batch("duplicate", "b"), Batch(" "));
            Assert.AreEqual(3, result.ExitCode);
            foreach (var expected in new[] { "cap of 2", "unknown", "more than once", "missing from the plan",
                "order 'a' before 'b'", "repeat ID 'duplicate'", "entry 4" })
                Assert.IsTrue(result.Errors.Any(e => e.Contains(expected)), string.Join(Environment.NewLine, result.Errors));
        }

        [TestMethod]
        public void BlockersAndSnapshotCannotBeOverridden()
        {
            var graph = Chain();
            graph["review"] = new JArray(Review("a","root"), Review("b","root", true), Review("c","root", true));
            Seal(graph);
            var plan = Plan(graph);
            plan["review"] = new JArray("a", "b", new JObject { ["project"] = "c", ["causeIds"] = new JArray("root") });
            Assert.AreEqual(4, PlanValidator.Validate(PlanGraph.Read(graph), plan).ExitCode);

            ((JArray)((JObject)((JArray)plan["review"])[2])["causeIds"]).Clear();
            var changed = PlanValidator.Validate(PlanGraph.Read(graph), plan);
            Assert.AreEqual(3, changed.ExitCode);
            StringAssert.Contains(changed.Errors.Single(), "must retain causes root");

            plan["review"] = new JArray();
            plan["batches"] = new JArray(Batch("reassigned", "a", "b", "c"));
            plan["maxBatchSize"] = 5;
            changed = PlanValidator.Validate(PlanGraph.Read(graph), plan);
            Assert.AreEqual(3, changed.ExitCode);
            Assert.IsTrue(changed.Errors.Any(e => e.Contains("blocked project 'a'")));
            Assert.IsTrue(changed.Errors.Any(e => e.Contains("controlled by the graph snapshot")));

            plan["graphFingerprint"] = "sha256:another";
            StringAssert.Contains(PlanValidator.Validate(PlanGraph.Read(graph), plan).Errors.Single(), "different graph fingerprint");
        }

        [TestMethod]
        public void ConsumerCannotBeScheduledWhileAPrerequisiteIsUnresolved()
        {
            var graph = Graph(2, new[] { "a", "b" }, Edge("a","b"));
            graph["review"] = new JArray(Review("a", "root"));
            Seal(graph);
            var plan = Plan(graph, Batch("consumer", "b"));
            plan["review"] = new JArray("a");
            var result = PlanValidator.Validate(PlanGraph.Read(graph), plan);
            StringAssert.Contains(result.Errors.Single(), "'b' before unresolved prerequisite 'a'");
        }

        [TestMethod]
        public void InvalidBatchEditReturnsThreeThroughTheExecutable()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "batch-validation-" + Guid.NewGuid()));
            try
            {
                var graph = Chain();
                var graphFile = Path.Combine(directory.FullName, "graph.json");
                var planFile = Path.Combine(directory.FullName, "plan.json");
                File.WriteAllText(graphFile, graph.ToString());
                File.WriteAllText(planFile, Plan(graph, Batch("middle","b"), Batch("outside","a","c")).ToString());
                StringAssert.Contains(CommandTests.Run(3, $"validate --graph \"{graphFile}\" --plan \"{planFile}\""),
                    "Batch cycle");
            }
            finally { directory.Delete(true); }
        }

        private static PlanValidation Validate(JObject graph, params JObject[] batches) =>
            PlanValidator.Validate(PlanGraph.Read(graph), Plan(graph, batches));

        private static JObject Plan(JObject graph, params JObject[] batches) =>
            new JObject { ["kind"] = "plan", ["schemaVersion"] = 1, ["graphFingerprint"] = graph["fingerprint"].DeepClone(),
                ["batches"] = new JArray(batches), ["review"] = new JArray() };

        private static JObject Chain() => Graph(3, new[] { "a", "b", "c" }, Edge("a","b"), Edge("b","c"));

        private static JObject Graph(int cap, string[] projects, params JObject[] edges)
        {
            var graph = new JObject
            {
                ["kind"] = "graph", ["schemaVersion"] = 1, ["policyVersion"] = 1,
                ["policy"] = new JObject { ["phase"] = "format", ["maxBatchSize"] = cap },
                ["scope"] = new JObject { ["projects"] = new JArray(projects) },
                ["projects"] = new JArray(projects.Select(id => new JObject { ["id"] = id })),
                ["review"] = new JArray(), ["edges"] = new JArray(edges)
            };
            Seal(graph);
            return graph;
        }

        private static void Seal(JObject graph) => graph["fingerprint"] = Contracts.Fingerprint(graph);

        private static JObject Review(string id, string cause, bool inherited = false) =>
            new JObject { ["project"] = id, ["inScope"] = true,
                ["directCauseIds"] = inherited ? new JArray() : new JArray(cause),
                ["inheritedCauseIds"] = inherited ? new JArray(cause) : new JArray() };

        private static JObject Edge(string from, string to) =>
            new JObject { ["prerequisite"] = from, ["consumer"] = to, ["hard"] = true };

        private static JObject Batch(string id, params string[] members) =>
            new JObject { ["id"] = id, ["members"] = new JArray(members) };
    }
}
