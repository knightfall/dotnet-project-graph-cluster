using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class AgreedPlanCheckTests
    {
        [TestMethod]
        public void ExistingMemberOrderAndTransitiveBatchClosureSatisfyNewConstraints()
        {
            var source = Graph();
            var candidate = Copy(source);
            Add(candidate,"a","b");
            Add(candidate,"a","d");
            var result = Compare(source,candidate);
            Assert.AreEqual(0,result.ExitCode);
            Assert.AreEqual(2,result.CompatibleChanges.Count);
            Assert.IsTrue(result.CompatibleChanges.Any(m => m.Contains("billing-core") && m.Contains("member order")));
            Assert.IsTrue(result.CompatibleChanges.Any(m => m.Contains("late") && m.Contains("prerequisite closure")));
        }

        [TestMethod]
        public void NewLaterRequirementViolatesAgreedBatchesEvenWhenFreshClusteringCanPass()
        {
            var source = Graph();
            var candidate = Copy(source);
            Add(candidate,"d","b");
            var result = Compare(source,candidate);
            Assert.AreEqual(3,result.ExitCode);
            StringAssert.Contains(result.Violations.Single(),"'late' → 'billing-core'");
            var regenerated = FrontierGreedy.Generate(candidate,PlanGraph.Read(candidate));
            Assert.AreEqual(0,regenerated.Validation.ExitCode);

            candidate = Copy(source);
            Add(candidate,"b","a");
            result = Compare(source,candidate);
            Assert.AreEqual(3,result.ExitCode);
            StringAssert.Contains(result.Violations.Single(),"follows its consumer inside the batch");

            candidate = Copy(source);
            Add(candidate,"d","z");
            result = Compare(source,candidate);
            Assert.AreEqual(3,result.ExitCode);
            StringAssert.Contains(result.Violations.Single(),"prerequisite is in a later accepted batch");
        }

        [TestMethod]
        public void MultipleNewEdgesBetweenParallelBatchesReportACycleWitness()
        {
            var source = Graph();
            var candidate = Copy(source);
            Add(candidate,"b","z");
            Add(candidate,"z","a");

            var result = Compare(source,candidate);

            Assert.AreEqual(3,result.ExitCode);
            Assert.AreEqual(0,result.Review.Count);
            var violation = result.Violations.Single();
            StringAssert.Contains(violation,"batch cycle: 'billing-core' → 'independent' → 'billing-core'");
            StringAssert.Contains(violation,"Constraint 'b' → 'z'");
            StringAssert.Contains(violation,"Constraint 'z' → 'a'");
            Assert.AreEqual(0,FrontierGreedy.Generate(candidate,PlanGraph.Read(candidate)).Validation.ExitCode);
        }

        [DataTestMethod]
        [DataRow("runtime", "System.Web")]
        [DataRow("format", "packagesConfig")]
        public void NewlyIntroducedPhaseRiskRequiresReviewWithEvidence(string phase, string kind)
        {
            var source = Graph();
            source["policy"]["phase"] = phase;
            Seal(source);
            var candidate = Copy(source);
            var project = candidate["projects"].Single(p => (string)p["id"] == "a");
            project["risks"] = new JArray(new JObject { ["kind"] = kind, ["evidenceId"] = "risk-1" });
            candidate["evidence"] = new JArray(new JObject { ["id"] = "risk-1", ["locator"] = "src/a.csproj" });
            Seal(candidate);

            var result = Compare(source,candidate);

            Assert.AreEqual(4,result.ExitCode);
            StringAssert.Contains(result.Review.Single(),$"Project 'a' has a new phase risk '{kind}'.");
            StringAssert.Contains(result.Review.Single(),"risk-1 src/a.csproj");
            Assert.AreEqual(0,Compare(candidate,candidate).ExitCode);
        }

        [TestMethod]
        public void NewParallelDependencyRequestsReview()
        {
            var source = Graph();
            var candidate = Copy(source);
            Add(candidate,"z","a");
            var result = Compare(source,candidate);
            Assert.AreEqual(4,result.ExitCode);
            StringAssert.Contains(result.Review.Single(),"'independent' → 'billing-core'");
            StringAssert.Contains(result.Review.Single(),"removes agreed parallelism");
        }

        [TestMethod]
        public void LostCoverageAndNewProjectsRequireReview()
        {
            var source = Graph();
            var candidate = Copy(source);
            ((JArray)candidate["coverage"])[0].Remove();
            ((JArray)candidate["projects"]).Add(new JObject { ["id"] = "new-project" });
            ((JArray)candidate["scope"]["projects"]).Add("new-project");
            Seal(candidate);
            var result = Compare(source,candidate);
            Assert.AreEqual(4,result.ExitCode);
            Assert.IsTrue(result.Review.Any(r => r.Contains("'a' lost capture coverage for release")));
            Assert.IsTrue(result.Review.Any(r => r.Contains("new-project")));
        }

        [TestMethod]
        public void TargetSetChangesRequireReviewEvenWhenTheProjectConeStaysTheSame()
        {
            var source = Graph();
            source["scope"]["mode"] = "solutionTarget";
            source["scope"]["target"] = "d";
            var singleList = Copy(source);
            singleList["scope"]["target"] = null;
            singleList["scope"]["targets"] = new JArray("d");
            Seal(source);
            Seal(singleList);
            Assert.AreEqual(0, Compare(source, singleList).ExitCode);

            var added = Copy(singleList);
            added["scope"]["targets"] = new JArray("d", "c");
            Seal(added);
            Assert.AreEqual(4, Compare(source, added).ExitCode);
            Assert.AreEqual(4, Compare(added, source).ExitCode);

            var reordered = Copy(added);
            reordered["scope"]["targets"] = new JArray("c", "d");
            Seal(reordered);
            Assert.AreEqual(0, Compare(added, reordered).ExitCode);

            foreach (var invalid in new[] { new JArray("d", "missing"), new JArray("d", "d"), new JArray() })
            {
                reordered["scope"]["targets"] = invalid;
                Seal(reordered);
                Assert.ThrowsException<InvalidDataException>(() => PlanGraph.Read(reordered));
            }
        }

        [TestMethod]
        public void RepeatedIdenticalChecksKeepTheApprovedBaselineBytes()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"agreed-check-" + Guid.NewGuid()));
            try
            {
                var source = Graph();
                var plan = Baseline(source);
                var graphPath = Path.Combine(root.FullName,"baseline-graph.json");
                var planPath = Path.Combine(root.FullName,"baseline-plan.json");
                var candidatePath = Path.Combine(root.FullName,"candidate.json");
                File.WriteAllText(graphPath,source.ToString());
                File.WriteAllText(planPath,plan.ToString());
                File.WriteAllText(candidatePath,source.ToString());
                var args = $"check-agreed --baseline-graph \"{graphPath}\" --baseline-plan \"{planPath}\" --candidate-graph \"{candidatePath}\"";
                var result = CommandTests.Run(0,args);
                StringAssert.Contains(result,"accepted schedule and coverage are unchanged");
                Assert.AreEqual(result,CommandTests.Run(0,args));
                Assert.AreEqual(plan.ToString(),File.ReadAllText(planPath));
                Assert.AreEqual(source.ToString(),File.ReadAllText(graphPath));

                var candidate = Copy(source);
                Add(candidate,"d","b");
                File.WriteAllText(candidatePath,candidate.ToString());
                StringAssert.Contains(CommandTests.Run(3,args),"'late' → 'billing-core'");
                StringAssert.Contains(CommandTests.Run(3,$"validate --graph \"{candidatePath}\" --plan \"{planPath}\""),
                    "different graph fingerprint");
                Assert.AreEqual(plan.ToString(),File.ReadAllText(planPath));
            }
            finally { root.Delete(true); }
        }

        private static AgreementResult Compare(JObject original, JObject candidate)
        {
            var baseline = PlanGraph.Read(original);
            return AgreedPlanCheck.Compare(original,baseline,PlanValidator.Validate(baseline,Baseline(original)),
                candidate,PlanGraph.Read(candidate));
        }

        private static JObject Graph()
        {
            var names = new[] { "a","b","c","d","z" };
            var graph = FrontierGreedyTests.Snapshot(4,names.Select(id => new JObject { ["id"] = id }),
                new[] { Edge("a","c"), Edge("c","d") });
            graph["coverage"] = new JArray(names.Select(id =>
                new JObject { ["project"] = id, ["selection"] = "release", ["status"] = "observed" }));
            Seal(graph);
            return graph;
        }

        private static JObject Baseline(JObject graph) => new JObject
        {
            ["kind"] = "plan", ["schemaVersion"] = 1, ["graphFingerprint"] = graph["fingerprint"].DeepClone(),
            ["batches"] = new JArray(Batch("late","d"), Batch("middle","c"), Batch("billing-core","a","b"), Batch("independent","z")),
            ["review"] = new JArray()
        };

        private static JObject Batch(string id, params string[] members) =>
            new JObject { ["id"] = id, ["members"] = new JArray(members) };
        private static JObject Edge(string from, string to) =>
            new JObject { ["prerequisite"] = from, ["consumer"] = to, ["hard"] = true };
        private static JObject Copy(JObject graph) => (JObject)graph.DeepClone();
        private static void Seal(JObject graph) => graph["fingerprint"] = Contracts.Fingerprint(graph);
        private static void Add(JObject graph, string from, string to)
        {
            ((JArray)graph["edges"]).Add(Edge(from,to));
            Seal(graph);
        }
    }
}
