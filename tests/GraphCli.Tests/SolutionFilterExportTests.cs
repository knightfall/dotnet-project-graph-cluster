using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using static GraphCli.Tests.ReportExportTests;

namespace GraphCli.Tests
{
    [TestClass]
    public class SolutionFilterExportTests
    {
        [TestMethod]
        public void SanitizedFilenamesHandleTraversalDevicesAndCaseInsensitiveCollisions()
        {
            var ids = new[] { "../", "A:?", "a/*", "A\\*", "CON.txt", "nul", "LPT1", "B001", "b001", new string('x', 180) };
            var names = SolutionFilterExport.Filenames(ids);
            CollectionAssert.AreEquivalent(names.ToArray(), SolutionFilterExport.Filenames(ids.Reverse()).ToArray());
            Assert.AreEqual(ids.Length, names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.AreEqual("B001.slnf", names["B001"]);
            foreach (var name in names.Values)
            {
                Assert.AreEqual(Path.GetFileName(name), name);
                Assert.IsFalse(name.StartsWith("..", StringComparison.Ordinal));
                Assert.IsFalse(name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
                Assert.IsTrue(name.EndsWith(".slnf", StringComparison.Ordinal));
                Assert.IsTrue(name.Length < 100);
            }
            Assert.AreEqual("batch-CON.txt.slnf", names["CON.txt"]);
            Assert.AreEqual(@"E:\projects\solution.sln", SolutionFilterExport.RelativePath(@"D:\reports\slnf", @"E:\projects\solution.sln"));
        }

        [TestMethod]
        public void ValidateExportsExactSolutionClosureThroughProjectsOutsideTheSolution()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-slnf-" + Guid.NewGuid())).FullName;
            try
            {
                CommandTests.WriteTargetedSolution(root);
                const string shared = "shared/shared.csproj";
                const string app = "appa/appa.csproj";
                const string tool = "appb/appb.csproj";
                const string external = "external-project.csproj";
                const string reached = "reached-project.csproj";
                const string binaryOnly = "binary-only.csproj";
                const string isolated = "isolated.csproj";
                var scope = new[] { shared, app, tool, external, reached, binaryOnly, isolated };
                var snapshot = FrontierGreedyTests.Snapshot(4,
                    scope.Concat(new[] { "outside/outside.csproj" }).Select(id => Project(id)),
                    new[] { Dependency(shared, external), Dependency(external, app), Dependency(shared, tool),
                        Dependency(reached, external, "transitiveBuild", false), Dependency(binaryOnly, app, "currentOutput") });
                snapshot["scope"] = new JObject
                {
                    ["mode"] = "solutionTarget", ["entryPoint"] = "targets.sln",
                    ["targets"] = new JArray(app, tool), ["projects"] = new JArray(scope)
                };
                snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
                var plan = Plan(snapshot, Batch("base", shared, external), Batch("app/unsafe", binaryOnly, reached, app),
                    Batch("app\\unsafe", tool), Batch("isolated", isolated));
                File.WriteAllText(Path.Combine(root, "graph.json"), snapshot.ToString());
                File.WriteAllText(Path.Combine(root, "plan.json"), plan.ToString());
                const string validate = "validate --graph graph.json --plan plan.json --emit-slnf --out ";
                var warnings = CommandTests.Run(0, validate + "first", root);
                StringAssert.Contains(warnings, "Batch 'base' requires direct project builds for: " + external + ".");
                StringAssert.Contains(warnings, "Batch 'app/unsafe' requires direct project builds for: " + binaryOnly + ".");
                StringAssert.Contains(warnings, "Batch 'isolated' requires direct project builds for: " + isolated + ".");
                Assert.IsFalse(warnings.Contains(reached));
                CommandTests.Run(0, validate + "second", root);
                var first = Path.Combine(root, "first", "slnf");
                var second = Path.Combine(root, "second", "slnf");
                foreach (var file in Directory.EnumerateFiles(first))
                    CollectionAssert.AreEqual(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(second, Path.GetFileName(file))));
                var filter = JObject.Parse(File.ReadAllText(Path.Combine(first, "app_unsafe.slnf")))["solution"];
                Assert.AreEqual(@"..\..\targets.sln", (string)filter["path"]);
                CollectionAssert.AreEqual(new[] { @"AppA\AppA.csproj", @"Shared\Shared.csproj" }, filter["projects"].Values<string>().ToArray());
                var index = File.ReadAllText(Path.Combine(first, "index.csv"));
                StringAssert.Contains(index, "ClosureProjectCount,MembersRequiringDirectBuild");
                StringAssert.Contains(index, "\"base\",\"base.slnf\",\"2\",\"1\",\"external-project.csproj\"");
                StringAssert.Contains(index, "\"app/unsafe\",\"app_unsafe.slnf\",\"3\",\"2\",\"binary-only.csproj\"");
                StringAssert.Contains(index, "\"app\\unsafe\",\"app_unsafe-2.slnf\",\"1\",\"2\",\"\"");
                StringAssert.Contains(index, "\"isolated\",\"isolated.slnf\",\"1\",\"0\",\"isolated.csproj\"");
                Assert.AreEqual(4, Directory.GetFiles(first, "*.slnf").Length);
            }
            finally { Directory.Delete(root, true); }
        }

        private static JObject Dependency(string from, string to, string kind = "projectBuild", bool hard = true)
        {
            var edge = Edge(from, to);
            edge["kind"] = kind;
            edge["hard"] = hard;
            return edge;
        }

        [TestMethod]
        public void ValidateRequiresOutputAndSkipsFiltersForProjectMode()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-slnf-project-" + Guid.NewGuid())).FullName;
            try
            {
                var snapshot = FrontierGreedyTests.Snapshot(4, new[] { Project("a") }, Array.Empty<JObject>());
                snapshot["scope"]["mode"] = "project";
                snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
                File.WriteAllText(Path.Combine(root, "graph.json"), snapshot.ToString());
                File.WriteAllText(Path.Combine(root, "plan.json"), Plan(snapshot, Batch("one", "a")).ToString());
                const string validate = "validate --graph graph.json --plan plan.json --emit-slnf";
                StringAssert.Contains(CommandTests.Run(2, validate, root), "requires --out");
                StringAssert.Contains(CommandTests.Run(0, validate + " --out output", root), "Skipping .slnf export.");
                Assert.IsFalse(Directory.Exists(Path.Combine(root, "output", "slnf")));
                Assert.IsTrue(File.Exists(Path.Combine(root, "output", "batch-graph.dot")));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
