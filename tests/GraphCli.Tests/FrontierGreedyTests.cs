using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class FrontierGreedyTests
    {
        [TestMethod]
        public void PairsDedicatedTestsAndKeepsWideSuiteAsRunOnlyForBothFeatures()
        {
            var graph = Snapshot(2, new[] { Project("billing","billing"), Project("orders","orders"),
                Suite("billing.tests","dedicated",new[] { "billing" },"billing"),
                Suite("integration","wide",new[] { "billing","orders" },"billing","orders") },
                new[] { Edge("billing","billing.tests"), Edge("billing","integration"), Edge("orders","integration") });
            var input = PlanGraph.Read(graph);
            var proposal = FrontierGreedy.Generate(graph, input);
            var batches = proposal.Validation.Assignments;
            Assert.AreEqual(batches["billing"].Id, batches["billing.tests"].Id);
            Assert.AreEqual(0, batches["billing"].Position);
            Assert.AreEqual(1, batches["billing.tests"].Position);
            StringAssert.Contains(proposal.Decisions[batches["billing"].Id].Members[1].Reason, "Dedicated tests");
            Assert.AreNotEqual(batches["billing"].Id, batches["orders"].Id);
            Assert.AreNotEqual(batches["orders"].Id, batches["integration"].Id);
            Assert.AreEqual(1, proposal.Plan["batches"].Single(b => (string)b["id"] == batches["integration"].Id)["members"].Count());

            var impact = PlanImpact.Measure(graph, input, proposal.Validation);
            Assert.IsTrue(impact[batches["billing"].Id].ValidationSuites.Contains("integration"));
            Assert.IsTrue(impact[batches["orders"].Id].ValidationSuites.Contains("integration"));
            Assert.AreEqual(4, batches.Count);
        }

        [TestMethod]
        public void PairsDedicatedSingleSubjectTestWithUnmoduledProductionSeedWithoutPullingOtherProduction()
        {
            var toolTests = Suite("tool.tests", "dedicated", new[] { "tool" });
            toolTests["test"]["subjects"] = new JArray("tool");
            var graph = Snapshot(4, new[] { Project("tool"), Project("consumer"), toolTests },
                new[] { Edge("tool", "tool.tests"), Edge("tool", "consumer") });
            var proposal = FrontierGreedy.Generate(graph, PlanGraph.Read(graph));
            var assignments = proposal.Validation.Assignments;
            Assert.AreEqual(assignments["tool"].Id, assignments["tool.tests"].Id);
            Assert.AreNotEqual(assignments["tool"].Id, assignments["consumer"].Id);
        }

        [TestMethod]
        public void GroupsFeatureSiblingsAndStopsForDifferentMigrationRisks()
        {
            var config = Project("compiler","payments");
            config["risks"] = new JArray(new JObject { ["kind"] = "classicWeb" });
            var graph = Snapshot(4, new[] { Project("shared"), Project("plugin-a","payments"), Project("plugin-b","payments"),
                Project("unrelated","orders"), config }, new[] { Edge("shared","plugin-a"), Edge("shared","plugin-b"),
                Edge("shared","unrelated"), Edge("plugin-a","compiler") });
            var proposal = FrontierGreedy.Generate(graph, PlanGraph.Read(graph));
            var assignments = proposal.Validation.Assignments;
            Assert.AreEqual(assignments["plugin-a"].Id, assignments["plugin-b"].Id);
            Assert.AreNotEqual(assignments["shared"].Id, assignments["plugin-a"].Id);
            Assert.AreNotEqual(assignments["unrelated"].Id, assignments["plugin-a"].Id);
            Assert.AreNotEqual(assignments["compiler"].Id, assignments["plugin-a"].Id);
            StringAssert.Contains(proposal.Decisions[assignments["plugin-a"].Id].Members[1].Reason, "shared direct prerequisite");
        }

        [TestMethod]
        public void ReportsWaitsAddedByPairingAndReadinessWhenSplitting()
        {
            var nodes = new[] { Project("00-helper"), Project("billing","billing"), Project("orders","orders"),
                Suite("billing.tests","dedicated",new[] { "billing" },"billing"), Project("validator-a"), Project("validator-b") };
            var edges = new[] { Edge("00-helper","billing.tests"), Edge("billing","billing.tests"), Edge("billing","orders"),
                Edge("00-helper","validator-a"), Edge("00-helper","validator-b") };
            var graph = Snapshot(4,nodes,edges);
            var input = PlanGraph.Read(graph);
            var paired = FrontierGreedy.Generate(graph,input);
            var batch = paired.Validation.Assignments["billing"].Id;
            Assert.AreEqual(batch, paired.Validation.Assignments["billing.tests"].Id);
            var impacts = PlanImpact.Measure(graph,input,paired.Validation);
            CollectionAssert.Contains(impacts[batch].AddedWaits.Single(w => w.Consumer == "orders").Projects,"billing.tests");
            var helper = paired.Validation.Assignments["00-helper"].Id;
            CollectionAssert.Contains(impacts[helper].AddedWaits.Single(w => w.Consumer == "orders").Projects,"00-helper");
            Assert.AreEqual(batch, impacts[helper].AddedWaits.Single(w => w.Consumer == "orders").ThroughBatch);

            graph["scope"]["projects"].Single(id => (string)id == "orders").Remove();
            Seal(graph);
            var targetInput = PlanGraph.Read(graph);
            var targeted = FrontierGreedy.Generate(graph,targetInput);
            var targetImpact = PlanImpact.Measure(graph,targetInput,targeted.Validation);
            Assert.IsFalse(targetImpact[targeted.Validation.Assignments["00-helper"].Id].AddedWaits
                .Single(w => w.Consumer == "orders").InScope);

            graph = Snapshot(4,nodes, edges.Take(3));
            var split = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
            batch = split.Validation.Assignments["billing"].Id;
            Assert.AreNotEqual(batch,split.Validation.Assignments["billing.tests"].Id);
            StringAssert.Contains(split.Decisions[batch].ClosingReason,"waiting for 00-helper");
        }

        [TestMethod]
        public void CapsAndInputPermutationPreserveValidDeterministicAssignments()
        {
            var nodes = new[] { Project("b","feature"), Project("a","feature"), Project("c","feature"), Project("z") };
            var edges = new[] { Edge("a","b"), Edge("b","c") };
            var graph = Snapshot(4,nodes,edges);
            var first = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
            graph = Snapshot(4,nodes.Reverse(),edges.Reverse());
            var second = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
            Assert.IsTrue(JToken.DeepEquals(first.Plan,second.Plan));
            CollectionAssert.AreEqual(first.Validation.Waves.ToArray(),second.Validation.Waves.ToArray());
            foreach (var id in first.Decisions.Keys)
            {
                Assert.AreEqual(first.Decisions[id].ClosingReason,second.Decisions[id].ClosingReason);
                CollectionAssert.AreEqual(first.Decisions[id].Members.Select(m => m.Reason).ToArray(),
                    second.Decisions[id].Members.Select(m => m.Reason).ToArray());
            }
            Assert.IsTrue(first.Plan["batches"].All(b => b["members"].Count() <= 4));
            graph = Snapshot(1,nodes,edges);
            var singletons = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
            Assert.IsTrue(singletons.Plan["batches"].All(b => b["members"].Count() == 1));
        }

        [TestMethod]
        public void AllReviewProjectsProduceAValidEmptySchedule()
        {
            var graph = Snapshot(4,new[] { Project("a") },new JObject[0]);
            graph["review"] = new JArray(new JObject { ["project"] = "a", ["directCauseIds"] = new JArray("broken"),
                ["inheritedCauseIds"] = new JArray() });
            Seal(graph);
            var proposal = FrontierGreedy.Generate(graph,PlanGraph.Read(graph));
            Assert.AreEqual(4,proposal.Validation.ExitCode);
            Assert.AreEqual(0,proposal.Plan["batches"].Count());
            Assert.AreEqual("a",(string)proposal.Plan["review"].Single()["project"]);
        }

        [DataTestMethod]
        [DataRow(10,12,false)]
        [DataRow(16,10,true)]
        public void RepresentativePlannerMeasurements(int features, int width, bool crossFeature)
        {
            var projects = new List<JObject>();
            var edges = new List<JObject>();
            string Id(int group, int index) => $"{group:D2}/{index:D2}";
            for (var feature = 0; feature < features; feature++)
            for (var position = 0; position < width; position++)
            {
                var id = Id(feature,position);
                projects.Add(position == width - 1 ? Suite(id,"dedicated",new[] { Id(feature,position - 1) },$"feature-{feature}") :
                    Project(id,$"feature-{feature}"));
                if (position > 0) edges.Add(Edge(Id(feature,(position - 1) / 2),id));
                if (position >= 4) edges.Add(Edge(Id(feature,position - 1),id));
                if (crossFeature && feature > 0 && position % 2 == 0)
                    edges.Add(Edge(Id(feature - 1,position / 2),id));
            }
            var graph = Snapshot(4,projects,edges);
            var input = PlanGraph.Read(graph);
            var overall = Stopwatch.StartNew();
            var proposal = FrontierGreedy.Generate(graph,input);
            var buildMs = overall.Elapsed.TotalMilliseconds;
            var impact = PlanImpact.Measure(graph,input,proposal.Validation);
            var impactMs = overall.Elapsed.TotalMilliseconds - buildMs;
            using (var process = Process.GetCurrentProcess())
                Console.WriteLine($"{projects.Count} projects, {edges.Count} constraints, {features} features, {impact.Count} batches, " +
                    $"planning and validation {buildMs:F2} ms, consumer impact {impactMs:F2} ms, test-host peak {process.PeakWorkingSet64 / 1048576.0:F1} MiB.");
            Assert.AreEqual(projects.Count,proposal.Validation.Assignments.Count);
        }

        internal static JObject Snapshot(int cap, IEnumerable<JObject> projects, IEnumerable<JObject> constraints)
        {
            var materialized = projects.Select(p => p.DeepClone()).ToList();
            var graph = new JObject { ["kind"] = "graph", ["schemaVersion"] = 1, ["policyVersion"] = 1,
                ["scope"] = new JObject { ["projects"] = new JArray(materialized.Select(p => (string)p["id"])) },
                ["policy"] = new JObject { ["phase"] = "format", ["maxBatchSize"] = cap }, ["projects"] = new JArray(materialized),
                ["review"] = new JArray(), ["edges"] = new JArray(constraints.Select(e => e.DeepClone())) };
            Seal(graph);
            return graph;
        }

        private static void Seal(JObject graph) => graph["fingerprint"] = Contracts.Fingerprint(graph);

        private static JObject Project(string id, string module = null) =>
            new JObject { ["id"] = id, ["name"] = id, ["module"] = module };

        private static JObject Suite(string id, string breadth, string[] references, params string[] modules) =>
            new JObject { ["id"] = id, ["name"] = id, ["test"] = new JObject { ["role"] = "test", ["breadth"] = breadth,
                ["modules"] = new JArray(modules), ["productionReferences"] = new JArray(references) } };

        private static JObject Edge(string from, string to) =>
            new JObject { ["prerequisite"] = from, ["consumer"] = to, ["hard"] = true, ["evidenceIds"] = new JArray(from + "-" + to) };
    }
}
