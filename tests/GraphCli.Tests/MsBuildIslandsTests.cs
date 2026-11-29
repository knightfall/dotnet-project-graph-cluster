using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class MsBuildIslandsTests
    {
        [TestMethod]
        public void TransitiveReductionKeepsReachabilityAndRemovesEveryShortcut()
        {
            var nodes = new[] { "a", "b", "c", "d", "e", "f" };
            var graph = new DirectedGraph(nodes, new[] { ("a", "b"), ("b", "c"), ("a", "c"), ("a", "d"), ("b", "e"), ("a", "e") });
            var reduction = graph.TransitiveReduction();
            CollectionAssert.AreEqual(new[] { "b", "d" }, reduction.After("a").ToArray());
            CollectionAssert.AreEqual(new[] { "c", "e" }, reduction.After("b").ToArray());
            foreach (var node in nodes)
                CollectionAssert.AreEquivalent(graph.Walk(new[] { node }).Keys.ToArray(), reduction.Walk(new[] { node }).Keys.ToArray());

            var slack = graph.Slack();
            Assert.AreEqual(0, slack["a"]);
            Assert.AreEqual(0, slack["b"]);
            Assert.AreEqual(1, slack["d"]);
            Assert.AreEqual(2, slack["f"]);
            CollectionAssert.AreEqual(new[] { "a,b,c,d,e", "f" }, graph.WeaklyConnectedComponents(nodes.Reverse())
                .Select(c => string.Join(",", c)).ToArray());
            var cycle = new DirectedGraph(new[] { "a", "b" }, new[] { ("a", "b"), ("b", "a") });
            Assert.ThrowsException<InvalidOperationException>(() => cycle.TransitiveReduction());
        }

        [TestMethod]
        public void PeelingSeparatesAncestorsFromDescendantsEvenWhenAnAlternatePathConnectsThem()
        {
            var projects = new[] { "abstractions", "generator", "generator-tests", "one", "two", "bypass" }.Select(id => Project(id));
            var snapshot = Snapshot(4, projects.ToArray(),
                ("abstractions", "generator"), ("generator", "generator-tests"), ("generator", "one"), ("generator", "two"),
                ("abstractions", "bypass"), ("bypass", "generator-tests"));
            var proposal = Generate(snapshot);
            var hub = proposal.Validation.Assignments["generator"].Id;
            var batch = proposal.Plan["batches"].Single(b => (string)b["id"] == hub);
            Assert.AreEqual("boundary", (string)batch["kind"]);
            CollectionAssert.AreEqual(new[] { "generator" }, batch["members"].Values<string>().ToArray());
            StringAssert.Contains(proposal.Decisions[hub].ClosingReason, "1 incoming and 3 outgoing");
            Assert.AreNotEqual(proposal.Validation.Assignments["abstractions"].Id, proposal.Validation.Assignments["generator-tests"].Id);
        }

        [TestMethod]
        public void RiskSplitRechecksConvexityAndDedicatedSuitesCanShareTheirSubjectsRiskGroup()
        {
            var suite = Project("test", "testRisk");
            suite["test"] = new JObject { ["role"] = "test", ["breadth"] = "dedicated", ["subjects"] = new JArray("c") };
            var snapshot = Snapshot(5, new[] { Project("a"), Project("b"), Project("c"), Project("legacy", "System.Web"), suite },
                ("a", "legacy"), ("legacy", "c"), ("a", "b"), ("b", "c"), ("c", "test"));
            var assignments = Generate(snapshot).Validation.Assignments;
            Assert.AreNotEqual(assignments["a"].Id, assignments["c"].Id);
            Assert.AreNotEqual(assignments["c"].Id, assignments["legacy"].Id);
            Assert.AreEqual(assignments["c"].Id, assignments["test"].Id);
        }

        [TestMethod]
        public void RefinesAQuotientCycleAmongIndividuallyConvexRiskGroups()
        {
            var projects = new[] { Project("a1", "a"), Project("a2", "a"), Project("b1", "b"),
                Project("b2", "b"), Project("c1", "c"), Project("c2", "c") };
            var snapshot = Snapshot(6, projects, ("a1", "a2"), ("b1", "b2"), ("c1", "c2"),
                ("a1", "b2"), ("b1", "c2"), ("c1", "a2"));
            var proposal = Generate(snapshot);
            Assert.AreEqual(4, proposal.Plan["batches"].Count());
            Assert.IsTrue(proposal.Decisions.Values.Any(d => d.ClosingReason.Contains("acyclic batch order")));
            Assert.AreEqual(6, proposal.Validation.Assignments.Count);
        }

        [TestMethod]
        public void PlanAndReasonsAreDeterministicAcrossPermutedInputsAndCapOneHasOnlySingletons()
        {
            var projects = new[] { Project("a"), Project("b"), Project("c"), Project("d"), Project("e") };
            var edges = new[] { ("a", "b"), ("a", "c"), ("a", "e"), ("b", "d"), ("c", "d") };
            var first = Generate(Snapshot(3, projects, edges));
            var second = Generate(Snapshot(3, projects.Reverse().ToArray(), edges.Reverse().ToArray()));
            Assert.AreEqual(first.Plan.ToString(), second.Plan.ToString());
            foreach (var id in first.Decisions.Keys)
            {
                Assert.AreEqual(first.Validation.Waves[id], second.Validation.Waves[id]);
                Assert.AreEqual(first.Decisions[id].ClosingReason, second.Decisions[id].ClosingReason);
                CollectionAssert.AreEqual(first.Decisions[id].Members.Select(p => p.Reason).ToArray(),
                    second.Decisions[id].Members.Select(p => p.Reason).ToArray());
            }
            var singles = Generate(Snapshot(1, projects, edges));
            Assert.AreEqual(projects.Length, singles.Plan["batches"].Count());
            Assert.IsTrue(singles.Plan["batches"].All(b => b["members"].Count() == 1));
        }

        [TestMethod]
        public void AllReviewRetainsCausesWithAnEmptySchedule()
        {
            var snapshot = Snapshot(4, new[] { Project("blocked") });
            snapshot["review"] = new JArray(new JObject { ["project"] = "blocked", ["directCauseIds"] = new JArray("broken"),
                ["inheritedCauseIds"] = new JArray() });
            snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
            var graph = PlanGraph.Read(snapshot);
            var proposal = MsBuildIslands.Generate(snapshot, graph);
            Assert.AreEqual(4, PlanValidator.Validate(graph, proposal.Plan).ExitCode);
            Assert.AreEqual(0, proposal.Plan["batches"].Count());
            Assert.AreEqual("broken", (string)proposal.Plan["review"].Single()["causeIds"].Single());
        }

        private static Proposal Generate(JObject snapshot)
        {
            var graph = PlanGraph.Read(snapshot);
            var proposal = MsBuildIslands.Generate(snapshot, graph);
            var result = PlanValidator.Validate(graph, proposal.Plan);
            Assert.AreEqual(0, result.ExitCode, string.Join(Environment.NewLine, result.Errors));
            CollectionAssert.AreEquivalent(graph.Scope.ToArray(), result.Assignments.Keys.ToArray());
            var topology = graph.SchedulableTopology();
            foreach (var batch in proposal.Plan["batches"])
            {
                var members = batch["members"].Values<string>().ToArray();
                var before = topology.Walk(members, reverse: true).Keys;
                var after = topology.Walk(members).Keys;
                CollectionAssert.AreEquivalent(members, before.Intersect(after, StringComparer.Ordinal).ToArray());
            }
            return proposal;
        }

        private static JObject Project(string id, string risk = null) => new JObject
        {
            ["id"] = id, ["name"] = id, ["module"] = "unrelated-" + id,
            ["risks"] = risk == null ? new JArray() : new JArray(new JObject { ["kind"] = risk })
        };

        private static JObject Snapshot(int cap, JObject[] projects, params (string From, string To)[] edges) =>
            FrontierGreedyTests.Snapshot(cap, projects, edges.Select(e => new JObject
            {
                ["prerequisite"] = e.From, ["consumer"] = e.To, ["hard"] = true,
                ["evidenceIds"] = new JArray(e.From + "-" + e.To)
            }));
    }
}
