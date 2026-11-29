using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GraphCli.Tests
{
    [TestClass]
    public class CommandTests
    {
        private static readonly string Root = ProjectPaths.Root(typeof(CommandTests).Assembly.Location);

        internal static string Run(int expectedExit, string arguments, string workingDirectory = null, bool stdoutOnly = false)
        {
            var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "msbuild-graph.exe");
            return RunProgram(executable, expectedExit, arguments, workingDirectory, stdoutOnly);
        }

        internal static string RunProgram(string executable, int expectedExit, string arguments, string workingDirectory, bool stdoutOnly = false)
        {
            using (var process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = workingDirectory ?? Root,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000))
                {
                    process.Kill();
                    Assert.Fail("Timed out: " + arguments);
                }
                Task.WaitAll(stdout, stderr);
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
        public void PlanRejectsInvalidArguments(string phase, string capAndTarget, string diagnostic)
        {
            var output = Run(2, $"plan tests/host/Host.sln --manifest examples/v1/manifest.json --max-batch-size {capAndTarget} --phase {phase} --out out");
            StringAssert.Contains(output, diagnostic);
        }

        [TestMethod]
        public void EvaluatesWebAndSdkImportsInOneProcess()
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
