using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class SchedulingGraphTests
    {
        [TestMethod]
        public void CrossConfigurationConflictBlocksOnlyItsDescendants()
        {
            var inventory = Projects("a", "b", "c", "d");
            var report = Report(Edge("a","b","Debug"), Edge("b","a","Release"), Edge("b","c","Release"));
            var graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            var cause = graph["causes"].Single();
            Assert.AreEqual("crossConfigurationCycle", (string)cause["kind"]);
            CollectionAssert.AreEqual(new[] { "a.csproj", "b.csproj" }, cause["projects"].Values<string>().ToArray());
            CollectionAssert.AreEquivalent(new[] { "Debug", "Release" }, cause["selections"].Values<string>().ToArray());
            Assert.AreEqual(1, (int)cause["downstreamCount"]);
            Assert.AreEqual("review", (string)Project(graph,"c")["disposition"]);
            Assert.AreEqual(0, (int)Project(graph,"d")["wave"]);
            var dependent = graph["review"].Single(r => (string)r["project"] == "c.csproj");
            Assert.AreEqual((string)cause["id"], (string)dependent["inheritedCauseIds"].Single());
            CollectionAssert.AreEqual(new[] { "b.csproj", "c.csproj" }, dependent["witnesses"].Single()["path"].Values<string>().ToArray());

            report.Observations.Reverse();
            var permuted = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.AreEqual((string)graph["fingerprint"], (string)permuted["fingerprint"]);
        }

        [TestMethod]
        public void ProjectsCollapsingDifferentFrameworkInstancesHaveAProjectionConflict()
        {
            var inventory = Projects("a", "b");
            var ab = Edge("a","b","Release");
            var ba = Edge("b","a","Release");
            ab.ProducerEvaluation = "a-net48";
            ab.ConsumerEvaluation = "b-net48";
            ba.ProducerEvaluation = "b-netstandard2";
            ba.ConsumerEvaluation = "a-netstandard2";
            var graph = SchedulingGraph.Create(inventory, Report(ab,ba), null, "format", 4);
            Assert.AreEqual("projectionCycle", (string)graph["causes"].Single()["kind"]);

            ba.ProducerEvaluation = "b-net48";
            ba.ConsumerEvaluation = "a-net48";
            graph = SchedulingGraph.Create(inventory, Report(ab,ba), null, "format", 4);
            Assert.AreEqual("evaluationCycle", (string)graph["causes"].Single()["kind"]);
        }

        [TestMethod]
        public void ReviewCountsDistinctDescendantsAndRetainsOverlappingCauses()
        {
            var inventory = Projects("a","b","c","d","e");
            var report = Report(Edge("a","b"),Edge("a","c"),Edge("b","d"),Edge("c","d"),Edge("e","d"));
            report.Coverage.Add(new Coverage { Project = "a.csproj", Selection = "Release", Status = "expectedMissing" });
            report.Coverage.Add(new Coverage { Project = "e.csproj", Selection = "Release", Status = "failed" });
            var graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            var causes = graph["causes"].ToDictionary(r => (string)r["projects"].Single());
            Assert.AreEqual(3, (int)causes["a.csproj"]["downstreamCount"]);
            Assert.AreEqual(1, (int)causes["e.csproj"]["downstreamCount"]);
            var blocked = graph["review"].Single(r => (string)r["project"] == "d.csproj");
            CollectionAssert.AreEquivalent(causes.Values.Select(r => (string)r["id"]).ToArray(),
                blocked["inheritedCauseIds"].Values<string>().ToArray());
            Assert.AreEqual(2, blocked["witnesses"].Count());
            report.Coverage.RemoveAt(0);
            var updated = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.AreEqual((string)causes["e.csproj"]["id"], (string)updated["causes"].Single()["id"]);
        }

        [TestMethod]
        public void TargetKeepsOtherConsumersVisibleAndBinaryOrderDependsOnPhase()
        {
            var inventory = Projects("shared","billing","orders","excluded");
            inventory.ById["excluded.csproj"].Mappings["Release"].Selected = false;
            var compatible = Edge("shared","orders");
            compatible.RequiresBuild = false;
            compatible.BinaryCompatibility = true;
            compatible.Kind = "currentOutput";
            var report = Report(Edge("shared","billing"), compatible);
            report.Coverage.Add(new Coverage { Project = "billing.csproj", Selection = "Release", Status = "observed" });
            var graph = SchedulingGraph.Create(inventory, report, "billing.csproj", "runtime", 4);
            CollectionAssert.AreEqual(new[] { "billing.csproj", "shared.csproj" }, graph["scope"]["projects"].Values<string>().ToArray());
            Assert.AreEqual("outsideScope", (string)Project(graph,"orders")["disposition"]);
            Assert.AreEqual("intentionallyExcluded", (string)Project(graph,"excluded")["disposition"]);
            Assert.AreEqual(1, (int)Project(graph,"billing")["wave"]);
            Assert.IsTrue((bool)graph["edges"].Single(e => (string)e["consumer"] == "orders.csproj")["hard"]);
            graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.IsFalse((bool)graph["edges"].Single(e => (string)e["consumer"] == "orders.csproj")["hard"]);
        }

        [TestMethod]
        public void SuiteBreadthUsesProductionModulesAndExcludesTestSupport()
        {
            var inventory = Projects("billing", "model", "orders", "helper", "suite");
            inventory.ById["billing.csproj"].SolutionFolder = "Billing";
            inventory.ById["model.csproj"].SolutionFolder = "Billing";
            inventory.ById["orders.csproj"].SolutionFolder = "Orders";
            Signal(inventory, "helper", "GraphTestSupport");
            Signal(inventory, "suite", "IsTestProject");
            var report = Report(Declaration("billing","suite"), Declaration("model","suite"), Declaration("helper","suite"));
            var graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.AreEqual("dedicated", (string)Project(graph,"suite")["test"]["breadth"]);
            report.Observations.Add(Declaration("orders","suite"));
            graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.AreEqual("wide", (string)Project(graph,"suite")["test"]["breadth"]);
            report.Observations.RemoveAt(3);
            inventory.Mode = "project";
            inventory.EntryPoint = "suite.csproj";
            graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.AreEqual("uncertain", (string)Project(graph,"suite")["test"]["breadth"]);
        }

        private static JToken Project(JObject graph, string name) =>
            graph["projects"].Single(p => (string)p["id"] == name + ".csproj");

        private static InventoryData Projects(params string[] names)
        {
            var result = new InventoryData { Mode = "solution", EntryPoint = "test.sln", ConsumerVisibility = "test visibility" };
            foreach (var name in names)
            {
                var id = name + ".csproj";
                var project = new InventoryProject { Id = id, Name = name, SolutionMember = true };
                project.Mappings.Add("Release", new SelectionMapping { Selected = true, Configuration = "Release", Platform = "AnyCPU" });
                result.ById.Add(id, project);
            }
            return result;
        }

        private static void Signal(InventoryData inventory, string name, string kind)
        {
            var project = inventory.ById[name + ".csproj"];
            var evaluation = new Evaluation { Id = name + "-evaluation", Selection = "Release", GlobalProperties = new SortedDictionary<string,string>() };
            evaluation.Signals.Add(new Signal { Kind = kind, Value = "true", Source = project.Id });
            project.Evaluations.Add(evaluation);
        }

        private static EvidenceReport Report(params Observation[] observations) =>
            new EvidenceReport { Observations = observations.ToList() };

        private static Observation Declaration(string from, string to) =>
            new Observation { Kind = "projectDeclaration", Prerequisite = from + ".csproj", Consumer = to + ".csproj", Selection = "Release" };

        private static Observation Edge(string from, string to, string context = "Release") =>
            new Observation { Kind = "projectBuild", Prerequisite = from + ".csproj", Consumer = to + ".csproj",
                RequiresBuild = true, Selection = context, Locator = "synthetic captured edge" };
    }
}
