using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class CaptureRunnerTests
    {
        private const string PlanOptions = " --phase runtime --max-batch-size 4";
        private const string BuildOptions = " --property NuGetAudit=false --property UseSharedCompilation=false --max-cpu 1";
        private readonly string root = Path.Combine(Path.GetTempPath(), "graph-capture-" + Guid.NewGuid().ToString("N"));

        [TestInitialize]
        public void MakeDirectory() => Directory.CreateDirectory(root);

        [TestCleanup]
        public void DeleteDirectory()
        {
            var git = Path.Combine(root, ".git");
            if (Directory.Exists(git))
                foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, true);
        }

        [DataTestMethod]
        [DataRow("--host unknown", "Use --host")]
        [DataRow("--host dotnet --msbuild alternate.exe", "conflicts")]
        [DataRow("--host msbuild --dotnet alternate.exe", "conflicts")]
        [DataRow("--msbuild alternate.exe --dotnet alternate.exe", "one executable override")]
        [DataRow("--selection Release|AnyCPU --configuration Debug", "cannot be combined")]
        [DataRow("--target App", "--target requires a solution input")]
        [DataRow("--property NotAnAssignment", "Expected Key=Value")]
        [DataRow("--msbuild-arg /BinaryLogger:override.binlog", "managed switch")]
        [DataRow("--max-cpu 0", "positive integer")]
        public void RejectsInvalidCaptureOptions(string options, string diagnostic)
        {
            File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            StringAssert.Contains(Run(2, "capture App.csproj --out new " + options), diagnostic);
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "new")));
        }

        [TestMethod]
        public void RejectsExistingDestinationsAndConflictingCaptureSources()
        {
            File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            StringAssert.Contains(Run(2, "capture App.csproj --out ."), "already exists");
            foreach (var options in new[] { "--manifest captured.json --capture", "--manifest captured.json --binlog log.binlog",
                "--capture --binlog log.binlog" })
                StringAssert.Contains(Run(2, "plan App.csproj --out new " + options + PlanOptions), "Specify exactly one");
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "new")));
        }

        [TestMethod]
        public void RecognizesSdkDeclarationsAndClassicImports()
        {
            var project = Path.Combine(root, "App.csproj");
            foreach (var text in new[] { "<Project Sdk='Microsoft.NET.Sdk' />", "<Project><Sdk Name='Microsoft.NET.Sdk' /></Project>",
                "<Project><Import Project='Sdk.props' Sdk='Microsoft.NET.Sdk' /></Project>" })
            {
                File.WriteAllText(project, text);
                Assert.IsTrue(CaptureRunner.IsSdkProject(project), text);
            }
            foreach (var text in new[] { "<Project />",
                "<Project Sdk='Microsoft.NET.Sdk'><Import Project='$(VSToolsPath)\\Microsoft.WebApplication.targets'/></Project>" })
            {
                File.WriteAllText(project, text);
                Assert.IsFalse(CaptureRunner.IsSdkProject(project), text);
            }
        }

        [TestMethod]
        public void NugetRestoreAlsoIdentifiesSdkAndLegacyPackageReferenceProjects()
        {
            var docs = new[]
            {
                "<Project Sdk='Microsoft.NET.Sdk'/>",
                "<Project><ItemGroup><PackageReference Include='Package'/></ItemGroup></Project>",
                "<Project><PropertyGroup><RestoreProjectStyle>PackageReference</RestoreProjectStyle></PropertyGroup></Project>",
                "<Project><ItemGroup><None Include='packages.config'/></ItemGroup></Project>"
            };
            var paths = docs.Select((text, i) =>
            {
                var file = Path.Combine(root, "Project" + i + ".csproj");
                File.WriteAllText(file, text);
                return file;
            }).ToArray();
            CollectionAssert.AreEqual(paths.Take(3).ToArray(), CaptureRunner.PackageReferenceProjects(paths).ToArray());
        }

        [TestMethod]
        public void MsbuildRestoreOptsIntoPackagesConfigAndRespectsOverrides()
        {
            const string property = "RestorePackagesConfig";
            var properties = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Assert.AreEqual("true", CaptureRunner.MsbuildRestoreProperties(properties, Array.Empty<string>())[property]);
            Assert.IsFalse(properties.ContainsKey(property));
            Assert.AreSame(properties, CaptureRunner.MsbuildRestoreProperties(properties, new[] { "/property:Other=true;restorePackagesConfig=false" }));
            properties[property] = "false";
            Assert.AreSame(properties, CaptureRunner.MsbuildRestoreProperties(properties, Array.Empty<string>()));
        }

        [TestMethod]
        public void LiveDotnetCaptureAndImportObserveEveryProject()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0", false);
            Run(0, "capture Targets.sln --host dotnet --restore --out captured" + BuildOptions + " --msbuild-arg /p:Fixture=enabled");
            var manifest = Contracts.Read(Path.Combine(root, "captured", "capture.json"), "capture");
            Assert.AreEqual("dotnet", (string)manifest["toolchain"]["host"]);
            Assert.IsFalse(string.IsNullOrEmpty((string)manifest["toolchain"]["sdkVersion"]));
            Assert.AreEqual("enabled", (string)manifest["captures"][0]["globalProperties"]["Fixture"]);
            Assert.AreEqual(64, ((string)manifest["captures"][0]["sha256"]).Length);
            Assert.IsNull(manifest["sourceRevision"]);
            var evidence = JObject.Parse(CommandTests.Run(0, "evidence Targets.sln --manifest captured/capture.json", root, true));
            Assert.AreEqual("matched", (string)evidence["captures"].Single()["status"]);
            Assert.AreEqual(4, evidence["coverage"].Count());
            Assert.IsTrue(evidence["coverage"].All(row => (string)row["status"] == "observed"));
            Run(0, "plan Targets.sln --manifest captured/capture.json --out planned" + PlanOptions);
            Run(0, "plan Targets.sln --capture --host dotnet --restore --out one-shot" + PlanOptions + BuildOptions);
            Assert.IsTrue(File.Exists(Path.Combine(root, "one-shot", "capture", "capture.json")));
            Assert.IsTrue(File.Exists(Path.Combine(root, "one-shot", "report.html")));
            Run(0, "plan Targets.sln --binlog captured/build-01.binlog --out imported" + PlanOptions);
            var imported = Contracts.Read(Path.Combine(root, "imported", "capture", "capture.json"), "capture");
            Assert.AreEqual("dotnet", (string)imported["toolchain"]["host"]);
            Assert.AreEqual((string)manifest["captures"][0]["sha256"], (string)imported["captures"][0]["sha256"]);
            Assert.AreEqual(0, JArray.Parse(File.ReadAllText(Path.Combine(root, "imported", "capture", "steps.json"))).Count);
            CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(root, "planned", "graph.json")),
                File.ReadAllBytes(Path.Combine(root, "imported", "graph.json")));
            Run(0, "capture Targets.sln --from-binlog captured/build-01.binlog --out standalone-import");
            var fromGraph = JObject.Parse(CommandTests.Run(0, "graph Targets.sln --binlog captured/build-01.binlog" + PlanOptions, root, true));
            Assert.IsTrue(fromGraph["coverage"].All(row => (string)row["status"] == "observed"));
        }

        [TestMethod]
        public void TargetedRestoreAndFailedBuildKeepTheHealthyConeUsable()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0");
            var solution = Path.Combine(root, "Targets.sln");
            File.WriteAllText(solution, File.ReadAllText(solution).Replace("Grouping", "G.$(%);@'").Replace("App.A", "A.p%p'$@;()"));
            var outside = Path.Combine(root, "Outside", "Outside.csproj");
            File.WriteAllText(outside, "<Project><Import Project=\"unrelated.targets\" /></Project>");
            var targetOptions = " --target AppA/AppA.csproj --target AppB";
            Run(0, "capture Targets.sln --restore --out targeted" + targetOptions + BuildOptions);
            var targeted = Contracts.Read(Path.Combine(root, "targeted", "capture.json"), "capture");
            CollectionAssert.AreEquivalent(new[] { "G________\\A_p_p______:Rebuild", "AppB:Rebuild" },
                targeted["captures"][0]["targets"].Values<string>().ToArray());
            Assert.AreEqual("dotnet", (string)targeted["toolchain"]["host"]);
            Run(0, "plan Targets.sln --manifest targeted/capture.json --out cone" + targetOptions + PlanOptions);

            File.WriteAllText(outside, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            Run(2, "capture Targets.sln --host dotnet --restore --out rejected" + BuildOptions);
            Assert.IsTrue(File.Exists(Path.Combine(root, "rejected", "build-01.binlog")));
            Assert.IsTrue(File.Exists(Path.Combine(root, "rejected", "steps.json")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "rejected", "capture.json")));
            Run(0, "capture Targets.sln --host dotnet --allow-failed-build --out accepted" + BuildOptions);
            Run(0, "plan Targets.sln --manifest accepted/capture.json --out recovered" + targetOptions + PlanOptions);
        }

        [TestMethod]
        public void ImportsProjectBuildWithoutExplicitConfigurationAndPlatform()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0", false);
            CommandTests.RunProgram("dotnet", 0, "restore AppB/AppB.csproj -p:NuGetAudit=false /nr:false", root);
            CommandTests.RunProgram("dotnet", 0, "msbuild AppB/AppB.csproj /t:Rebuild /p:UseSharedCompilation=false /nr:false /bl:default.binlog", root);
            Run(0, "plan AppB/AppB.csproj --binlog default.binlog --out imported" + PlanOptions);
            var graph = JObject.Parse(File.ReadAllText(Path.Combine(root, "imported", "graph.json")));
            Assert.AreEqual(2, graph["coverage"].Count());
            Assert.IsTrue(graph["coverage"].All(row => (string)row["status"] == "observed"));
        }

        [TestMethod]
        public void AutoHostHonorsAnExplicitExecutable()
        {
            File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            StringAssert.Contains(Run(2, "capture App.csproj --msbuild nonexistent.exe --out result"),
                "No executable for --msbuild");
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "result")));
        }

        [TestMethod]
        public void LiveCaptureReconcilesDirtyTrackedInputs()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0", false);
            CommandTests.RunProgram("git", 0, "init -q", root);
            CommandTests.RunProgram("git", 0, "add -- Targets.sln Shared AppA AppB Outside", root);
            CommandTests.RunProgram("git", 0, "-c user.name=Fixture -c user.email=fixture@example.invalid commit --no-gpg-sign -qm fixture", root);
            Run(0, "capture AppB/AppB.csproj --host dotnet --restore --out clean" + BuildOptions);
            Assert.AreEqual(40, ((string)Contracts.Read(Path.Combine(root, "clean", "capture.json"), "capture")["sourceRevision"]).Length);
            File.AppendAllText(Path.Combine(root, "Shared", "Marker.cs"), "\npublic class AddedSinceCommit {}");
            Run(0, "plan AppB/AppB.csproj --capture --host dotnet --out dirty" + PlanOptions + BuildOptions);
            var manifest = Contracts.Read(Path.Combine(root, "dirty", "capture", "capture.json"), "capture");
            Assert.IsNull(manifest["sourceRevision"]);
            var graph = JObject.Parse(File.ReadAllText(Path.Combine(root, "dirty", "graph.json")));
            Assert.AreEqual(2, graph["coverage"].Count());
            Assert.IsTrue(graph["coverage"].All(row => (string)row["status"] == "observed"));
        }

        private string Run(int code, string arguments) => CommandTests.Run(code, arguments, root);
    }
}
