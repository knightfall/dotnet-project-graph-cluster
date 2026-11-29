using System;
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
                var cliName = OperatingSystem.IsWindows() ? "msbuild-graph.exe" : "msbuild-graph";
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
            }
            finally { Directory.Delete(fixture, true); }
        }

        [TestMethod]
        public void ExplicitDesktopProbeUsesTheBundledWorker()
        {
            StringAssert.Contains(CommandTests.Run(0, "probe tests/host/Web/Common.csproj --eval-host msbuild"), "net472-host");
        }
    }
}
