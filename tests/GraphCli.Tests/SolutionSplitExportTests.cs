using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class SolutionSplitExportTests
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "graph-split-" + Guid.NewGuid().ToString("N"));

        [TestInitialize]
        public void MakeDirectory() => Directory.CreateDirectory(root);

        [TestCleanup]
        public void DeleteDirectory() => Directory.Delete(root, true);

        [DataTestMethod]
        [DataRow("--sln-prefix sample", "options require")]
        [DataRow("--emit-slnx --sln-scope unrelated", "Use --sln-scope")]
        [DataRow("--emit-sln --sln-group wave,unknown", "Use --sln-group")]
        public void RejectsInvalidSplitOptions(string options, string diagnostic) =>
            StringAssert.Contains(Run(2, "validate --graph absent.json --plan absent.json --out output " + options), diagnostic);

        [TestMethod]
        public void ExportsBuildableDeterministicSolutionsAndRegeneratesEditedBatches()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0", false);
            var hidden = Directory.CreateDirectory(Path.Combine(root, "Hidden")).FullName;
            File.WriteAllText(Path.Combine(hidden, "Hidden.csproj"), "<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(hidden, "Marker.cs"), "public class HiddenMarker {}");
            var app = Path.Combine(root, "AppB", "AppB.csproj");
            File.WriteAllText(app, File.ReadAllText(app).Replace("</ItemGroup>", "<ProjectReference Include='../Hidden/Hidden.csproj'/></ItemGroup>"));
            var outside = Path.Combine(root, "Outside", "Outside.csproj");
            File.WriteAllText(outside, File.ReadAllText(outside).Replace("</PropertyGroup>", "<IsTestProject>true</IsTestProject></PropertyGroup>"));
            var source = Path.Combine(root, "Targets.sln");
            const string appGuid = "{21A457AB-2ACC-4426-8401-000000000001}";
            const string sharedGuid = "{21A457AB-2ACC-4426-8401-000000000000}";
            const string emptyGuid = "{21A457AB-2ACC-4426-8401-000000000009}";
            var sourceText = File.ReadAllText(source);
            sourceText = sourceText.Replace(@"Project(""{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}"") = ""App.A""",
                                            @"Project(""{9A19103F-16F7-4668-BE54-9A1E7A4F7556}"") = ""App.A""");
            sourceText = Regex.Replace(sourceText, "^Global\\r?$",
                $"Project(\"{{2150E333-8FDC-42A3-9474-1A3956D46DE8}}\") = \"Unused\", \"Unused\", \"{emptyGuid}\"\r\nEndProject\r\nGlobal", RegexOptions.Multiline);
            sourceText = Regex.Replace(sourceText, "^    " + Regex.Escape(appGuid) + @"\.Release\|Any CPU\.Build\.0 = Release\|Any CPU\r?$",
                $"    {appGuid}.Release|Any CPU.Build.0 = Release|Any CPU\r\n    {appGuid}.Release|Any CPU.Deploy.0 = Release|Any CPU", RegexOptions.Multiline);
            File.WriteAllText(source, sourceText);
            Run(0, "capture Targets.sln --host dotnet --restore --property NuGetAudit=false --property UseSharedCompilation=false --max-cpu 1 --out captured");
            const string plan = "plan Targets.sln --manifest captured/capture.json --phase runtime --max-batch-size 4 --strategy islands"
                + " --emit-sln --emit-slnx --emit-slnf --sln-group batch,wave --sln-group cone --out ";
            Run(0, plan + "first");
            Run(0, plan + "second");
            RegisterParser();
            foreach (var format in new[] { "sln", "slnx" })
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "first", format)))
                {
                    CollectionAssert.AreEqual(File.ReadAllBytes(file),
                        File.ReadAllBytes(Path.Combine(root, "second", format, Path.GetFileName(file))));
                    if (file.EndsWith(".sln", StringComparison.Ordinal)) ParseClassic(file);
                    if (file.EndsWith(".slnx", StringComparison.Ordinal)) Assert.AreEqual("Solution", XDocument.Load(file).Root.Name.LocalName);
                }

            var solutionPath = Path.Combine(root, "first", "sln", "scope.sln");
            var scope = File.ReadAllText(solutionPath);
            CollectionAssert.AreEqual(new byte[] { 0xef, 0xbb, 0xbf }, File.ReadAllBytes(solutionPath).Take(3).ToArray());
            StringAssert.Contains(scope, @"Project(""{9A19103F-16F7-4668-BE54-9A1E7A4F7556}"") = ""App.A""");
            StringAssert.Contains(scope, appGuid);
            StringAssert.Contains(scope, sharedGuid + ".Release|Any CPU.ActiveCfg = Debug|Any CPU");
            StringAssert.Contains(scope, appGuid + ".Release|Any CPU.Deploy.0");
            StringAssert.Contains(scope, "NestedProjects");
            Assert.IsFalse(scope.Contains(emptyGuid));
            StringAssert.Contains(scope, @"Hidden\Hidden.csproj");
            var xml = XDocument.Load(Path.Combine(root, "first", "slnx", "scope.slnx"));
            Assert.IsTrue(xml.Descendants("Folder").Any(folder => (string)folder.Attribute("Name") == "/Grouping/"));
            Assert.IsTrue(xml.Descendants("BuildDependency").Any(e => ((string)e.Attribute("Project")).EndsWith("/Shared.csproj")));
            Assert.IsTrue(xml.Descendants("BuildType").Any(e => (string)e.Attribute("Project") == "Debug"));
            foreach (var file in new[] { "first/sln/B001.sln", "first/slnx/B001.slnx", "first/sln/scope.sln", "first/slnx/scope.slnx" })
                CommandTests.RunProgram("dotnet", 0, $"build {file} -c Release -p:NuGetAudit=false -p:UseSharedCompilation=false /m:1 /nr:false", root);

            var edited = JObject.Parse(File.ReadAllText(Path.Combine(root, "first", "plan.json")));
            var firstBatch = edited["batches"].First;
            firstBatch["id"] = "../B:unsafe";
            File.WriteAllText(Path.Combine(root, "edited.json"), edited.ToString());
            Run(0, "validate --graph first/graph.json --plan edited.json --out edited --emit-sln --emit-slnx");
            var regenerated = Directory.GetFiles(Path.Combine(root, "edited", "sln"), "*B_unsafe.sln").Single();
            ParseClassic(regenerated);
            var name = Path.GetFileName(regenerated);
            StringAssert.Contains(File.ReadAllText(Path.Combine(root, "edited", "report.md")), name);
            StringAssert.Contains(File.ReadAllText(Path.Combine(root, "edited", "report.html")), name);
            foreach (var file in Directory.GetFiles(Path.Combine(root, "edited", "sln"), "*.sln")) ParseClassic(file);
            foreach (var file in Directory.GetFiles(Path.Combine(root, "edited", "slnx"), "*.slnx")) XDocument.Load(file);

            var baseDir = Directory.CreateDirectory(Path.Combine(root, "target location")).FullName;
            Run(0, "validate --graph first/graph.json --plan first/plan.json --out lean --emit-sln --emit-slnx --sln-scope members"
                + " --sln-group cone --sln-prefix ../Billing- --sln-flatten-folders --sln-exclude-tests --sln-path-base \"target location\"");
            var lean = Directory.GetFiles(Path.Combine(root, "lean", "sln"), "*Billing-scope.sln").Single();
            var copied = Path.Combine(baseDir, Path.GetFileName(lean));
            File.Copy(lean, copied);
            ParseClassic(copied);
            var flat = File.ReadAllText(copied);
            Assert.IsFalse(flat.Contains("NestedProjects"));
            Assert.IsFalse(flat.Contains("Outside.csproj"));
            StringAssert.Contains(flat, @"..\Shared\Shared.csproj");
            Assert.IsFalse(XDocument.Load(Directory.GetFiles(Path.Combine(root, "lean", "slnx"), "*.slnx").Single())
                .Descendants("Folder").Any());
        }

        [TestMethod]
        public void ProjectModeExportsClosureAndCountsOmittedPrerequisites()
        {
            CommandTests.WriteTargetedSolution(root, "net10.0", false);
            Run(0, "capture AppB/AppB.csproj --host dotnet --restore --out capture --max-cpu 1 --property NuGetAudit=false");
            const string plan = "plan AppB/AppB.csproj --manifest capture/capture.json --phase runtime --max-batch-size 1 --emit-sln";
            Run(0, plan + " --out closure");
            Run(0, plan + " --sln-scope members --out members");
            RegisterParser();
            foreach (var report in new[] { "closure", "members" })
                foreach (var file in Directory.GetFiles(Path.Combine(root, report, "sln"), "*.sln")) ParseClassic(file);
            var index = File.ReadAllText(Path.Combine(root, "members", "sln", "index.csv"));
            StringAssert.Contains(index, "\"members\",\"1\",\"1\",\"1\",\"1\"");
            Run(0, "validate --graph closure/graph.json --plan closure/plan.json --emit-sln --emit-slnx --out validated");
            foreach (var file in Directory.GetFiles(Path.Combine(root, "validated", "sln"), "*.sln")) ParseClassic(file);
            foreach (var file in Directory.GetFiles(Path.Combine(root, "validated", "slnx"), "*.slnx")) XDocument.Load(file);
        }

        [TestMethod]
        public void AddedProjectMappingsUseCapturedConfigurationAndPlatform()
        {
            WriteCapturedMapping("Release", "x64");
            Run(0, "validate --graph graph.json --plan plan.json --out split --emit-sln --emit-slnx");
            var classicFile = Path.Combine(root, "split", "sln", "B001.sln");
            RegisterParser();
            ParseClassic(classicFile);
            var classic = File.ReadAllText(classicFile);
            StringAssert.Contains(classic, "Debug|Any CPU.ActiveCfg = Release|x64");
            StringAssert.Contains(classic, "Release|Any CPU.Build.0 = Release|x64");
            var xml = XDocument.Load(Path.Combine(root, "split", "slnx", "B001.slnx"));
            Assert.IsTrue(xml.Descendants("BuildType").Any(rule => (string)rule.Attribute("Solution") == "Debug|Any CPU" &&
                (string)rule.Attribute("Project") == "Release"));
            Assert.IsTrue(xml.Descendants("Platform").Any(rule => (string)rule.Attribute("Solution") == "Release|Any CPU" &&
                (string)rule.Attribute("Project") == "x64"));
        }

        [DataTestMethod]
        [DataRow("Release\rnext", "x64")]
        [DataRow("Release\nnext", "x64")]
        [DataRow("Release|next", "x64")]
        [DataRow("Release\"next", "x64")]
        [DataRow("Release", "x64\rnext")]
        [DataRow("Release", "x64\nnext")]
        [DataRow("Release", "x64|next")]
        [DataRow("Release", "x64\"next")]
        [DataRow("Release", "x64=next")]
        public void ValidateRejectsInvalidClassicConfigurationMappings(string configuration, string platform)
        {
            WriteCapturedMapping(configuration, platform);
            StringAssert.Contains(Run(2, "validate --graph graph.json --plan plan.json --out split --emit-sln"),
                "configuration or platform name cannot be represented");
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "split")));
        }

        [DataTestMethod]
        [DataRow(@"\\nonexistent.invalid\share")]
        [DataRow("//nonexistent.invalid/share")]
        [DataRow(@"\\?\C:\")]
        [DataRow(@"\\.\C:\")]
        [DataRow("file://nonexistent.invalid/share")]
        public void ValidationDiscardsRemoteAndDeviceCapturePaths(string unsafeRoot)
        {
            var reports = Directory.CreateDirectory(Path.Combine(root, "reports")).FullName;
            var graphFile = Path.Combine(reports, "graph.json");
            var solution = Path.Combine(root, "App.sln");
            File.WriteAllText(solution, "");
            var graph = new JObject { ["scope"] = new JObject { ["mode"] = "solution", ["entryPoint"] = "App.sln" } };
            var metadataPath = Path.Combine(reports, "run-metadata.json");
            var metadata = new JObject
            {
                ["inputRoot"] = unsafeRoot,
                ["inputEntry"] = unsafeRoot + "/App.sln",
                ["manifest"] = new JObject { ["repositoryRoot"] = unsafeRoot }
            };
            File.WriteAllText(metadataPath, metadata.ToString());
            Assert.AreEqual(solution, SolutionFilterExport.ForValidation(graph, graphFile).Entry);

            metadata["inputRoot"] = root;
            File.WriteAllText(metadataPath, metadata.ToString());
            var source = SolutionFilterExport.ForValidation(graph, graphFile);
            Assert.AreEqual(solution, source.Entry);
            Assert.AreEqual(root, source.Root);
        }

        private void WriteCapturedMapping(string configuration, string platform)
        {
            const string id = "only.csproj";
            File.WriteAllText(Path.Combine(root, "Only.csproj"), "<Project />");
            var project = ReportExportTests.Project(id);
            project["contexts"] = new JArray("actual");
            var snapshot = FrontierGreedyTests.Snapshot(4, new[] { project }, Array.Empty<JObject>());
            snapshot["scope"]["mode"] = "project";
            snapshot["scope"]["entryPoint"] = id;
            snapshot["contexts"] = new JArray(new JObject
            {
                ["id"] = "actual", ["selection"] = "release", ["configuration"] = configuration,
                ["platform"] = platform, ["outer"] = false
            });
            snapshot["fingerprint"] = Contracts.Fingerprint(snapshot);
            File.WriteAllText(Path.Combine(root, "graph.json"), snapshot.ToString());
            File.WriteAllText(Path.Combine(root, "plan.json"),
                ReportExportTests.Plan(snapshot, ReportExportTests.Batch("B001", id)).ToString());
        }

        private static void RegisterParser()
        {
            var msbuild = Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH");
            var visualStudio = Environment.GetEnvironmentVariable("VisualStudioVersion");
            try { Toolset.Register(); }
            finally
            {
                Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", msbuild);
                Environment.SetEnvironmentVariable("VisualStudioVersion", visualStudio);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ParseClassic(string path) => SolutionFile.Parse(path);

        private string Run(int code, string arguments) => CommandTests.Run(code, arguments, root);
    }
}
