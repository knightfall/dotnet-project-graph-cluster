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
            var graph = SchedulingGraph.Create(inventory, report, new[] { "billing.csproj" }, "runtime", 4);
            CollectionAssert.AreEqual(new[] { "billing.csproj", "shared.csproj" }, graph["scope"]["projects"].Values<string>().ToArray());
            Assert.AreEqual("outsideScope", (string)Project(graph,"orders")["disposition"]);
            Assert.AreEqual("intentionallyExcluded", (string)Project(graph,"excluded")["disposition"]);
            Assert.AreEqual(1, (int)Project(graph,"billing")["wave"]);
            Assert.IsTrue((bool)graph["edges"].Single(e => (string)e["consumer"] == "orders.csproj")["hard"]);
            graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            Assert.IsFalse((bool)graph["edges"].Single(e => (string)e["consumer"] == "orders.csproj")["hard"]);
        }

        [TestMethod]
        public void MultipleTargetsKeepSharedAndCrossConfigurationPrerequisitesAndRequireCoverageForEachTarget()
        {
            var inventory = Projects("shared", "debug", "app", "tools", "outside");
            var evidence = Report(Edge("shared", "app"), Edge("shared", "tools"), Edge("debug", "tools", "Debug"),
                Edge("tools", "outside"));
            foreach (var project in new[] { "shared", "debug", "app" })
                evidence.Coverage.Add(new Coverage { Project = project + ".csproj", Selection = "Release", Status = "observed" });
            var targets = new[] { "tools.csproj", "app.csproj", "tools.csproj" };
            var graph = SchedulingGraph.Create(inventory, evidence, targets, "runtime", 4);
            CollectionAssert.AreEqual(new[] { "app.csproj", "tools.csproj" }, graph["scope"]["targets"].Values<string>().ToArray());
            CollectionAssert.AreEqual(new[] { "app.csproj", "debug.csproj", "shared.csproj", "tools.csproj" },
                graph["scope"]["projects"].Values<string>().ToArray());
            Assert.AreEqual("review", (string)Project(graph, "tools")["disposition"]);
            Assert.AreEqual("outsideScope", (string)Project(graph, "outside")["disposition"]);
            Assert.AreEqual("expectedMissing", (string)graph["causes"].Single()["kind"]);
            Assert.AreEqual("tools.csproj", (string)graph["causes"].Single()["projects"].Single());
            var permuted = SchedulingGraph.Create(inventory, evidence, targets.Reverse().Skip(1).ToArray(), "runtime", 4);
            Assert.AreEqual(graph.ToString(), permuted.ToString());
        }

        [DataTestMethod]
        [DataRow("failed", "unrelated.csproj", 0)]
        [DataRow("failed", "app.csproj", 1)]
        [DataRow("failed", null, 1)]
        [DataRow("unavailable", "unrelated.csproj", 1)]
        public void FailedCapturesOnlyReuseObservedProjectsWhenAllErrorsAreAttributedOutsideScope(
            string status, string errorProject, int inScopeReviews)
        {
            var inventory = Projects("app", "unrelated");
            var evidence = Report();
            var capture = new CaptureResult { Selection = "Release", Status = status };
            capture.ErrorProjects.Add(errorProject);
            evidence.Captures.Add(capture);
            evidence.Coverage.Add(new Coverage { Project = "app.csproj", Selection = "Release", Status = "observed" });
            evidence.Coverage.Add(new Coverage { Project = "unrelated.csproj", Selection = "Release", Status = "failed" });
            var full = SchedulingGraph.Create(inventory, evidence, null, "runtime", 4);
            Assert.AreEqual(2, PlanGraph.Read(full).Reviews.Count);
            var targeted = SchedulingGraph.Create(inventory, evidence, new[] { "app.csproj" }, "runtime", 4);
            Assert.AreEqual(inScopeReviews, PlanGraph.Read(targeted).Reviews.Count);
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

        [TestMethod]
        public void SuiteBreadthReducesTransitiveFrameworkPrerequisitesAndHandlesUnmoduledSingleSubject()
        {
            var inventory = Projects("framework", "core", "tokens", "tokens-tests", "tool", "tool-tests", "web", "roles", "specs");
            inventory.ById["tokens.csproj"].SolutionFolder = "Modules";
            inventory.ById["tokens.csproj"].Id = "src/modules/acme.tokens/acme.tokens.csproj";
            inventory.ById.Remove("tokens.csproj");
            inventory.ById.Add("src/modules/acme.tokens/acme.tokens.csproj",
                new InventoryProject { Id = "src/modules/acme.tokens/acme.tokens.csproj", Name = "Acme.Tokens", SolutionFolder = "Modules", SolutionMember = true,
                    Mappings = { ["Release"] = new SelectionMapping { Selected = true, Configuration = "Release", Platform = "AnyCPU" } } });
            inventory.ById["roles.csproj"].SolutionFolder = "Roles";
            inventory.ById["tool.csproj"].SolutionFolder = "Tools";
            Signal(inventory, "tokens-tests", "IsTestProject");
            Signal(inventory, "tool-tests", "IsTestProject");
            Signal(inventory, "specs", "IsTestProject");

            var tokensId = "src/modules/acme.tokens/acme.tokens.csproj";
            var solutionOnly = new Observation { Kind = "solutionDependency", Prerequisite = "roles.csproj", Consumer = "web.csproj", RequiresBuild = true, Selection = "Release" };
            var report = Report(
                Declaration("framework", "core"),
                new Observation { Kind = "projectDeclaration", Prerequisite = "framework.csproj", Consumer = tokensId, Selection = "Release" },
                new Observation { Kind = "projectDeclaration", Prerequisite = "core.csproj", Consumer = tokensId, Selection = "Release" },
                Declaration("framework", "tokens-tests"),
                Declaration("core", "tokens-tests"),
                new Observation { Kind = "projectDeclaration", Prerequisite = tokensId, Consumer = "tokens-tests.csproj", Selection = "Release" },
                Declaration("tool", "tool-tests"),
                Declaration("framework", "web"),
                solutionOnly,
                Declaration("framework", "specs"),
                Declaration("roles", "specs"),
                Declaration("web", "specs"));

            var graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            var tokensTests = Project(graph, "tokens-tests")["test"];
            Assert.AreEqual("dedicated", (string)tokensTests["breadth"]);
            CollectionAssert.AreEqual(new[] { tokensId }, tokensTests["subjects"].Values<string>().ToArray());

            var toolTests = Project(graph, "tool-tests")["test"];
            Assert.AreEqual("dedicated", (string)toolTests["breadth"]);
            CollectionAssert.AreEqual(new[] { "tool.csproj" }, toolTests["subjects"].Values<string>().ToArray());

            var specs = Project(graph, "specs")["test"];
            Assert.AreEqual("wide", (string)specs["breadth"]);
        }

        [TestMethod]
        public void SubjectReductionStaysScopedToEvaluationContextAndPreservesRoleUncertainty()
        {
            // Finding 1: A Debug-only edge A -> B must not hide A from a Release suite referencing A and B.
            var inventory = Projects("a", "b", "suite");
            inventory.ById["a.csproj"].SolutionFolder = "Alpha";
            inventory.ById["b.csproj"].SolutionFolder = "Beta";
            Signal(inventory, "suite", "IsTestProject");
            var debugEdge = new Observation { Kind = "projectDeclaration", Prerequisite = "a.csproj", Consumer = "b.csproj", Selection = "Debug" };
            var report = Report(debugEdge, Declaration("a", "suite"), Declaration("b", "suite"));
            var graph = SchedulingGraph.Create(inventory, report, null, "format", 4);
            var suite = Project(graph, "suite")["test"];
            Assert.AreEqual("wide", (string)suite["breadth"]);
            CollectionAssert.AreEquivalent(new[] { "a.csproj", "b.csproj" }, suite["subjects"].Values<string>().ToArray());

            // Also verify evaluation-instance isolation within the same selection (e.g. net48 vs net10.0).
            var tfmReport = Report(
                new Observation { Kind = "projectDeclaration", Prerequisite = "a.csproj", Consumer = "b.csproj", Selection = "Release", ProducerEvaluation = "a-net48", ConsumerEvaluation = "b-net48" },
                new Observation { Kind = "projectDeclaration", Prerequisite = "a.csproj", Consumer = "suite.csproj", Selection = "Release", ProducerEvaluation = "a-net10", ConsumerEvaluation = "suite-net10" },
                new Observation { Kind = "projectDeclaration", Prerequisite = "b.csproj", Consumer = "suite.csproj", Selection = "Release", ProducerEvaluation = "b-net10", ConsumerEvaluation = "suite-net10" });
            graph = SchedulingGraph.Create(inventory, tfmReport, null, "format", 4);
            Assert.AreEqual("wide", (string)Project(graph, "suite")["test"]["breadth"]);

            // Finding 2: Project-mode support helper removed by subject reduction must still keep suite uncertain.
            var projectInventory = Projects("helper", "billing", "billing-suite");
            projectInventory.Mode = "project";
            projectInventory.EntryPoint = "billing-suite.csproj";
            projectInventory.ById["billing.csproj"].SolutionFolder = "Billing";
            Signal(projectInventory, "helper", "GraphTestSupport");
            Signal(projectInventory, "billing-suite", "IsTestProject");
            var projectReport = Report(Declaration("helper", "billing"), Declaration("helper", "billing-suite"), Declaration("billing", "billing-suite"));
            graph = SchedulingGraph.Create(projectInventory, projectReport, null, "format", 4);
            Assert.AreEqual("uncertain", (string)Project(graph, "billing-suite")["test"]["breadth"]);
        }

        [TestMethod]
        public void ModuleResolutionSkipsLifecycleFoldersAndFoldsDottedFeatureFamilies()
        {
            var inventory = new InventoryData { Mode = "solution", EntryPoint = "test.sln", ConsumerVisibility = "test visibility" };
            void Add(string id, string name, string folder)
            {
                inventory.ById.Add(id, new InventoryProject { Id = id, Name = name, SolutionFolder = folder, SolutionMember = true,
                    Mappings = { ["Release"] = new SelectionMapping { Selected = true, Configuration = "Release", Platform = "AnyCPU" } } });
            }
            Add("src/modules/acme.media/acme.media.csproj", "Acme.Media", "Modules.Deprecated");
            Add("src/modules/acme.mediapicker/acme.mediapicker.csproj", "Acme.MediaPicker", "Modules.Deprecated");
            Add("src/modules/acme.scripting/acme.scripting.csproj", "Acme.Scripting", "Modules");
            Add("src/modules/acme.scripting.dlr/acme.scripting.dlr.csproj", "Acme.Scripting.Dlr", "Modules");
            Add("src/specs/acme.profile/acme.profile.csproj", "Acme.Profile", "Specs");
            Add("acme platform/modules/groups/acme.modules.groups.csproj", "Acme.Modules.Groups", "Acme Platform/Modules");
            Add("acme platform/modules/samples/acme.contact.mvc/acme.contact.mvc.csproj", "Acme.Contact.Mvc", "Acme Platform/Modules/Sample Modules");
            Add("acme platform/tests/unit/acme.tests.core.csproj", "Acme.Tests.Core", "Acme Platform/Tests/Unit");
            Add("acme platform/support/acme.log4net.csproj", "Acme.Log4Net", "Acme Platform/Support Projects");
            Add("acme.admin/library/acme.admin.library.csproj", "Acme.Admin.Library", "Acme.Admin/Library");
            Add("acme.admin/editbar/acme.editbar.ui.csproj", "Acme.EditBar.UI", "Acme.Admin/EditBar");

            var graph = SchedulingGraph.Create(inventory, Report(), null, "format", 4);
            string ModuleOf(string id) => (string)graph["projects"].Single(p => (string)p["id"] == id)["module"];
            Assert.AreEqual("acme.media", ModuleOf("src/modules/acme.media/acme.media.csproj"));
            Assert.AreEqual("acme.mediapicker", ModuleOf("src/modules/acme.mediapicker/acme.mediapicker.csproj"));
            Assert.AreEqual("acme.scripting", ModuleOf("src/modules/acme.scripting/acme.scripting.csproj"));
            Assert.AreEqual("acme.scripting", ModuleOf("src/modules/acme.scripting.dlr/acme.scripting.dlr.csproj"));
            Assert.IsNull(ModuleOf("src/specs/acme.profile/acme.profile.csproj"));
            Assert.AreEqual("groups", ModuleOf("acme platform/modules/groups/acme.modules.groups.csproj"));
            Assert.AreEqual("acme.contact.mvc", ModuleOf("acme platform/modules/samples/acme.contact.mvc/acme.contact.mvc.csproj"));
            Assert.IsNull(ModuleOf("acme platform/tests/unit/acme.tests.core.csproj"));
            Assert.IsNull(ModuleOf("acme platform/support/acme.log4net.csproj"));
            Assert.AreEqual("acme.admin", ModuleOf("acme.admin/library/acme.admin.library.csproj"));
            Assert.AreEqual("editbar", ModuleOf("acme.admin/editbar/acme.editbar.ui.csproj"));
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
