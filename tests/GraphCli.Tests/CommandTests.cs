using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class CommandTests
    {
        private static readonly string Root = ProjectPaths.Root(typeof(CommandTests).Assembly.Location);

        internal static string Run(int expectedExit, string arguments, string workingDirectory = null, bool stdoutOnly = false)
        {
            var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, OperatingSystem.IsWindows() ? "project-graph.exe" : "project-graph");
            return RunProgram(executable, expectedExit, arguments, workingDirectory, stdoutOnly);
        }

        internal static string RunProgram(string executable, int expectedExit, string arguments, string workingDirectory, bool stdoutOnly = false,
            Action<ProcessStartInfo> configure = null)
        {
            var start = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = workingDirectory ?? Root,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // Persistent build servers can keep a captured stdout/stderr pipe open after the command exits.
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["UseSharedCompilation"] = "false";
            configure?.Invoke(start);
            using (var process = Process.Start(start))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000))
                {
                    process.Kill(entireProcessTree: true);
                    Assert.Fail("Timed out: " + arguments);
                }
                if (!Task.WaitAll(new Task[] { stdout, stderr }, TimeSpan.FromSeconds(10)))
                    Assert.Fail("Child process output did not close: " + arguments);
                var output = stdout.Result + stderr.Result;
                Assert.AreEqual(expectedExit, process.ExitCode, output);
                return stdoutOnly ? stdout.Result : output;
            }
        }

        [TestMethod]
        public void HelpDocumentsTheInvocation()
        {
            StringAssert.Contains(Run(0, "--help"), "--max-batch-size");
        }

        [DataTestMethod]
        [DataRow("runtime", "0", "positive integer")]
        [DataRow("other", "4", "--phase runtime or format")]
        [DataRow("format", "4 --target Common", "Ambiguous target")]
        [DataRow("format", "4 --target Sdk --target Common", "Ambiguous target 'Common'")]
        [DataRow("format", "4 --target Sdk --target Missing", "Unknown solution target 'Missing'")]
        [DataRow("format", "4 --target Sdk --target", "Supply a value for --target")]
        public void PlanRejectsInvalidArguments(string phase, string capAndTarget, string diagnostic)
        {
            var output = Run(2, $"plan tests/host/Host.sln --manifest examples/v1/manifest.json --max-batch-size {capAndTarget} --phase {phase} --out out");
            StringAssert.Contains(output, diagnostic);
        }

        [TestMethod]
        public void TargetFlagsRequireSolutionInput()
        {
            var output = Run(2, "graph tests/host/Sdk/Common.csproj --manifest examples/v1/manifest.json " +
                "--phase runtime --max-batch-size 4 --target Sdk --target Common");
            StringAssert.Contains(output, "--target requires a solution input.");
        }

        [TestMethod]
        public void TargetedSolutionBuildUnifiesPrerequisitesAndKeepsUnbuiltConsumersVisible()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-targets-" + Guid.NewGuid())).FullName;
            try
            {
                WriteTargetedSolution(root);
                RunProgram("dotnet", 0, "restore Targets.sln -p:NuGetAudit=false /m:1 /nr:false", root);
                const string build = "msbuild Targets.sln /p:Configuration=Release \"/p:Platform=Any CPU\" /p:UseSharedCompilation=false /m:1 /nr:false";
                RunProgram("dotnet", 0, build + @" ""/t:Grouping\App_A:Rebuild;AppB:Rebuild"" /bl:targeted.binlog", root);
                WriteTargetManifest(root, "targeted", " AppB:Rebuild ; App.A:Rebuild ");
                const string args = "Targets.sln --manifest targeted.json --phase runtime --max-batch-size 4";
                const string first = " --target AppB --target App.A";
                const string second = " --target AppA/AppA.csproj --target AppB --target app.a";
                var json = Run(0, "graph " + args + first, root, true);
                Assert.AreEqual(json, Run(0, "graph " + args + second, root, true));
                var graph = JObject.Parse(json);
                CollectionAssert.AreEqual(new[] { "appa/appa.csproj", "appb/appb.csproj" },
                    graph["scope"]["targets"].Values<string>().ToArray());
                CollectionAssert.AreEqual(new[] { "appa/appa.csproj", "appb/appb.csproj", "shared/shared.csproj" },
                    graph["scope"]["projects"].Values<string>().ToArray());
                var scoped = PlanGraph.Read(graph);
                foreach (var id in scoped.Scope)
                    Assert.AreEqual("observed", (string)graph["coverage"].Single(c => (string)c["project"] == id)["status"]);
                Assert.AreEqual("outsideScope", (string)graph["projects"].Single(p => (string)p["id"] == "broken/broken.vbproj")["disposition"]);
                Assert.IsTrue(graph["edges"].Any(e => (string)e["prerequisite"] == "shared/shared.csproj" &&
                    (string)e["consumer"] == "appa/appa.csproj" && (string)e["kind"] == "solutionDeclaration" && (bool)e["hard"]));

                Run(0, "plan " + args + first + " --out first", root);
                Run(0, "plan " + args + second + " --out second", root);
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "first")).Where(f => Path.GetFileName(f) != "run-metadata.json"))
                    CollectionAssert.AreEqual(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(root, "second", Path.GetFileName(file))));
                var plan = JObject.Parse(File.ReadAllText(Path.Combine(root, "first", "plan.json")));
                CollectionAssert.AreEquivalent(scoped.Scope.ToArray(), plan["batches"].SelectMany(b => b["members"]).Values<string>().ToArray());
                StringAssert.Contains(File.ReadAllText(Path.Combine(root, "first", "report.md")), "Outside (outside/outside.csproj) (outside this scope)");
                Run(0, "validate --graph first/graph.json --plan first/plan.json", root);

                RunProgram("dotnet", 1, build + " /t:Rebuild /bl:failed.binlog", root);
                WriteTargetManifest(root, "failed", "Rebuild");
                Run(0, "plan Targets.sln --manifest failed.json --phase runtime --max-batch-size 4" + first + " --out recovered", root);
                Run(0, "validate --graph recovered/graph.json --plan recovered/plan.json", root);
            }
            finally { Directory.Delete(root, true); }
        }

        private static void WriteTargetManifest(string root, string name, string targets)
        {
            File.WriteAllText(Path.Combine(root, name + ".json"), new JObject
            {
                ["kind"] = "capture", ["schemaVersion"] = 1, ["repositoryRoot"] = ".", ["entryPoint"] = "Targets.sln",
                ["captures"] = new JArray(new JObject
                {
                    ["id"] = "release", ["entryPoint"] = "Targets.sln", ["configuration"] = "Release", ["platform"] = "Any CPU",
                    ["targets"] = new JArray(targets), ["logPath"] = name + ".binlog"
                })
            }.ToString());
        }

        internal static void WriteTargetedSolution(string root, string framework = "net48", bool includeBroken = true)
        {
            string GuidFor(int project) => $"{{21A457AB-2ACC-4426-8401-000000000{project:000}}}";
            var projects = includeBroken ? new[] { "Shared", "AppA", "AppB", "Outside", "Broken" } :
                new[] { "Shared", "AppA", "AppB", "Outside" };
            var solution = new StringBuilder("Microsoft Visual Studio Solution File, Format Version 12.00\r\n");
            for (var i = 0; i < projects.Length; i++)
            {
                var name = projects[i];
                var extension = name == "Broken" ? "vbproj" : "csproj";
                var type = name == "Broken" ? "{F184B08F-C81C-45F6-A57F-5ABD9991F28F}" : "{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}";
                var display = name == "AppA" ? "App.A" : name;
                solution.AppendLine($@"Project(""{type}"") = ""{display}"", ""{name}\{name}.{extension}"", ""{GuidFor(i)}""");
                if (name == "AppA")
                    solution.AppendLine($"  ProjectSection(ProjectDependencies) = postProject\r\n    {GuidFor(0)} = {GuidFor(0)}\r\n  EndProjectSection");
                solution.AppendLine("EndProject");
                var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                var reference = name == "AppB" ? "Shared" : name == "Outside" ? "AppA" : null;
                var items = reference == null ? "" : $@"<ItemGroup><ProjectReference Include=""..\{reference}\{reference}.csproj"" /></ItemGroup>";
                var fail = name == "Broken" ? @"<Target Name=""ExpectedFailure"" BeforeTargets=""CoreCompile""><Error Text=""Unrelated fixture failure"" /></Target>" : "";
                File.WriteAllText(Path.Combine(directory, $"{name}.{extension}"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup>
  {items}{fail}
</Project>");
                if (extension == "csproj") File.WriteAllText(Path.Combine(directory, "Marker.cs"), $"public class {name}Marker {{ }}");
            }
            solution.AppendLine($@"Project(""{{2150E333-8FDC-42A3-9474-1A3956D46DE8}}"") = ""Grouping"", ""Grouping"", ""{GuidFor(5)}""
EndProject
Global
  GlobalSection(SolutionConfigurationPlatforms) = preSolution
    Release|Any CPU = Release|Any CPU
  EndGlobalSection
  GlobalSection(ProjectConfigurationPlatforms) = postSolution");
            for (var i = 0; i < projects.Length; i++)
            {
                var configuration = i == 0 ? "Debug" : "Release";
                solution.AppendLine($"    {GuidFor(i)}.Release|Any CPU.ActiveCfg = {configuration}|Any CPU");
                solution.AppendLine($"    {GuidFor(i)}.Release|Any CPU.Build.0 = {configuration}|Any CPU");
            }
            solution.AppendLine($@"  EndGlobalSection
  GlobalSection(NestedProjects) = preSolution
    {GuidFor(1)} = {GuidFor(5)}
  EndGlobalSection
EndGlobal");
            File.WriteAllText(Path.Combine(root, "Targets.sln"), solution.ToString());
        }

        [TestMethod]
        public void EvaluatesMixedWebAndSdkInputsInDesktopWorker()
        {
            // Optional local SDK pin for machines with side-by-side SDKs.
            var folder = Path.Combine(Path.GetTempPath(), "graph-probe-" + Guid.NewGuid());
            Directory.CreateDirectory(folder);
            try
            {
                var source = Path.Combine(Root, "tests", "host");
                foreach (var file in new[] { @"Web\Common.csproj", @"Sdk\Common.csproj", @"Sdk\Marker.cs" })
                {
                    var target = Path.Combine(folder, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(Path.Combine(source, file), target);
                }
                var sdk = Environment.GetEnvironmentVariable("GRAPH_TEST_SDK_VERSION");
                if (sdk != null)
                {
                    Version.Parse(sdk);
                    File.WriteAllText(Path.Combine(folder, "global.json"),
                        "{\"sdk\":{\"version\":\"" + sdk + "\",\"rollForward\":\"disable\"}}");
                }
                var output = Run(0, @"probe Web\Common.csproj Sdk\Common.csproj", folder);
                StringAssert.Contains(output, "net472-host");
                StringAssert.Contains(output, "x64");
                StringAssert.Contains(output, @"WebApplications\Microsoft.WebApplication.targets");
                StringAssert.Contains(output, "Compile Marker.cs from");
                StringAssert.Contains(output, "Microsoft.NET.Sdk.DefaultItems.props");
                if (sdk != null) StringAssert.Contains(output, "SDK " + sdk);
                Console.WriteLine(string.Join(Environment.NewLine, Array.FindAll(output.Split('\n'),
                    l => l.StartsWith("Visual Studio") || l.StartsWith("Project ") || l.StartsWith("SDK ") || l.StartsWith("Compile "))));
            }
            finally { Directory.Delete(folder, true); }
        }

        [TestMethod]
        public void BrokenImportIncludesProjectToolsetAndMissingPath()
        {
            var output = Run(2, "probe tests/host/Broken.csproj");
            StringAssert.Contains(output, "Broken.csproj");
            StringAssert.Contains(output, "MSBuild.exe");
            StringAssert.Contains(output, @"missing\Microsoft.WebApplication.targets");
        }

        [TestMethod]
        public void UnknownVersionIsAnInputError()
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "{\"kind\":\"plan\",\"schemaVersion\":9}");
                StringAssert.Contains(Run(2, $"validate --graph examples/v1/graph.json --plan \"{path}\""), "schemaVersion 1");
            }
            finally { File.Delete(path); }
        }

        [TestMethod]
        public void ExamplePinsItsGraph()
        {
            var graph = Contracts.Read(Path.Combine(Root, "examples/v1/graph.json"), "graph");
            var plan = Contracts.Read(Path.Combine(Root, "examples/v1/plan.json"), "plan");
            Assert.AreEqual((string)graph["fingerprint"], Contracts.Fingerprint(graph));
            Assert.AreEqual((string)graph["fingerprint"], (string)plan["graphFingerprint"]);
        }

        [TestMethod]
        public void PathsUseDirectoryIdentityAndTagExternalReferences()
        {
            Assert.AreEqual("sdk/common.csproj", ProjectPaths.Id(@"C:\Repo", @"C:\REPO\Web\..\Sdk\Common.csproj"));
            Assert.AreEqual("external:../repo2/sdk/common.csproj", ProjectPaths.Id(@"C:\Repo", @"C:\Repo2\Sdk\Common.csproj"));
        }
    }
}
