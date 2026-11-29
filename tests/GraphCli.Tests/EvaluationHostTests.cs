using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class EvaluationHostTests
    {
        [TestMethod]
        public void SdkEvaluationAndDataCommandsWorkWithWorkerAndVsUnavailable()
        {
            var fixture = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "graph-evaluation-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                CommandTests.WriteTargetedSolution(fixture, "net10.0", false);
                var output = Directory.CreateDirectory(Path.Combine(fixture, "cli")).FullName;
                var cliName = OperatingSystem.IsWindows() ? "project-graph.exe" : "project-graph";
                foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
                    File.Copy(file, Path.Combine(output, Path.GetFileName(file)));
                Assert.IsFalse(Directory.Exists(Path.Combine(output, "net472-host")));
                string Run(int code, string arguments) => CommandTests.RunProgram(Path.Combine(output, cliName), code, arguments,
                    fixture, configure: start => start.Environment["GRAPH_VS_INSTANCE"] = Path.Combine(fixture, "MissingVisualStudio"));
                Run(0, "--help");
                Run(0, "capture Targets.sln --host dotnet --restore --property NuGetAudit=false --property UseSharedCompilation=false --max-cpu 1 --out captured");
                var inventory = Run(0, "inventory Targets.sln --manifest captured/capture.json");
                StringAssert.Contains(inventory, ".NET SDK");
                Assert.IsFalse(inventory.Contains("net472-host"));
                var evidence = Run(0, "evidence Targets.sln --manifest captured/capture.json --eval-host dotnet");
                StringAssert.Contains(evidence, "\"status\": \"observed\"");
                const string plan = "plan Targets.sln --manifest captured/capture.json --phase runtime --max-batch-size 4";
                StringAssert.Contains(Run(0, plan + " --out planned"), ".NET SDK");
                StringAssert.Contains(Run(0, plan + " --eval-host dotnet --out explicit"), ".NET SDK");
                CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(fixture, "planned", "graph.json")),
                    File.ReadAllBytes(Path.Combine(fixture, "explicit", "graph.json")));
                Run(0, "validate --graph planned/graph.json --plan planned/plan.json --out validated --emit-slnf --emit-sln --emit-slnx");
                Run(0, "check-agreed --baseline-graph planned/graph.json --baseline-plan planned/plan.json --candidate-graph explicit/graph.json");
                var graph = JObject.Parse(File.ReadAllText(Path.Combine(fixture, "planned", "graph.json")));
                Assert.AreEqual(4, graph["coverage"].Count());
                Assert.IsTrue(graph["coverage"].All(row => (string)row["status"] == "observed"));
                StringAssert.Contains(Run(2, "probe AppB/AppB.csproj --eval-host msbuild"), "evaluation worker is missing");
                File.WriteAllText(Path.Combine(fixture, "Outside", "Outside.csproj"), "<Project><Broken></Project>");
                var recovered = Run(0, "inventory Targets.sln --manifest captured/capture.json");
                StringAssert.Contains(recovered, ".NET SDK");
                StringAssert.Contains(recovered, "\"name\": \"AppB\"");
                StringAssert.Contains(recovered, "Cannot evaluate outside/outside.csproj");
            }
            finally { Directory.Delete(fixture, true); }
        }

        [TestMethod]
        public void ExplicitDesktopProbeUsesTheBundledWorker()
        {
            StringAssert.Contains(CommandTests.Run(0, "probe tests/host/Web/Common.csproj --eval-host msbuild"), "net472-host");
        }

        [TestMethod]
        public void ClassicSolutionInventoryFallsBackToWorkerWhenSdkDiscoveryIsUnavailable()
        {
            var fixture = Directory.CreateTempSubdirectory("graph-no-sdk-").FullName;
            try
            {
                const string guid = "{176D1E13-3F94-45C0-8401-000000000010}";
                File.WriteAllText(Path.Combine(fixture, "Legacy.sln"), $@"Microsoft Visual Studio Solution File, Format Version 12.00
Project(""{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}"") = ""Legacy"", ""Legacy.csproj"", ""{guid}""
EndProject
Global
  GlobalSection(SolutionConfigurationPlatforms) = preSolution
    Release|Any CPU = Release|Any CPU
  EndGlobalSection
  GlobalSection(ProjectConfigurationPlatforms) = postSolution
    {guid}.Release|Any CPU.ActiveCfg = Release|Any CPU
    {guid}.Release|Any CPU.Build.0 = Release|Any CPU
  EndGlobalSection
EndGlobal");
                File.WriteAllText(Path.Combine(fixture, "Legacy.csproj"), @"<Project xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <PropertyGroup><TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion><OutputPath>bin\Release</OutputPath></PropertyGroup>
  <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />
</Project>");
                File.WriteAllText(Path.Combine(fixture, "capture.json"), new JObject
                {
                    ["kind"] = "capture", ["schemaVersion"] = 1, ["entryPoint"] = "Legacy.sln",
                    ["captures"] = new JArray(new JObject { ["id"] = "release", ["entryPoint"] = "Legacy.sln",
                        ["configuration"] = "Release", ["platform"] = "Any CPU" })
                }.ToString());
                void HideSdk(ProcessStartInfo start)
                {
                    start.Environment["PATH"] = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    foreach (var key in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_HOST_PATH", "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR" })
                        start.Environment.Remove(key);
                }
                var cli = Path.Combine(AppContext.BaseDirectory, "project-graph.exe");
                const string command = "inventory Legacy.sln --manifest capture.json";
                StringAssert.Contains(CommandTests.RunProgram(cli, 2, command + " --eval-host dotnet", fixture, configure: HideSdk),
                    "Install a .NET SDK");
                var output = CommandTests.RunProgram(cli, 0, command, fixture, configure: HideSdk);
                StringAssert.Contains(output, "net472-host");
                StringAssert.Contains(output, "\"id\": \"legacy.csproj\"");
            }
            finally { Directory.Delete(fixture, true); }
        }
    }
}
