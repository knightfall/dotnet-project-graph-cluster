using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class ToolPackagingTests
    {
        private const string PackageId = "Knightfall.ProjectGraph";
        private const string CommandName = "project-graph";
        private const string WorkerName = "project-graph-net472.exe";
        private const string TestVersion = "0.0.0-test.1";
        private const string ToolFolder = "tools/net10.0/any/";

        [TestMethod]
        public void PackedToolInstallsAndRunsSdkAndDesktopWorkflows()
        {
            var repo = ProjectPaths.Root(typeof(ToolPackagingTests).Assembly.Location);
            var root = Directory.CreateTempSubdirectory("graph-tool-").FullName;
            try
            {
                var package = Environment.GetEnvironmentVariable("GRAPH_TEST_TOOL_PACKAGE");
                var builtHere = string.IsNullOrWhiteSpace(package);
                if (builtHere)
                {
                    var feed = Path.Combine(root, "packages");
                    var output = CommandTests.RunProgram("dotnet", 0,
                        $"pack src/GraphCli/GraphCli.csproj -c Release --no-restore -p:Version={TestVersion} -o {CaptureRunner.Quote(feed)}", repo);
                    Assert.IsFalse(Regex.IsMatch(output, @"\bNU5\d{3}\b"), output);
                    package = Directory.GetFiles(feed, "*.nupkg").Single();
                }
                var version = InspectPackage(package);
                if (builtHere) Assert.AreEqual(TestVersion, version);

                var configuration = Path.Combine(root, "NuGet.Config");
                File.WriteAllText(configuration, "<configuration><packageSources><clear/></packageSources></configuration>");
                var toolPath = Path.Combine(root, "installed");
                var cache = Path.Combine(root, "nuget-cache");
                var source = Path.GetDirectoryName(Path.GetFullPath(package));
                CommandTests.RunProgram("dotnet", 0, $"tool install {PackageId} --tool-path {CaptureRunner.Quote(toolPath)}" +
                    $" --add-source {CaptureRunner.Quote(source)} --configfile {CaptureRunner.Quote(configuration)} --version {version}",
                    root, configure: start => start.Environment["NUGET_PACKAGES"] = cache);
                try
                {
                    var exe = Path.Combine(toolPath, OperatingSystem.IsWindows() ? CommandName + ".exe" : CommandName);
                    string Run(string args, string workingDirectory = null) =>
                        CommandTests.RunProgram(exe, 0, args, workingDirectory ?? root);
                    foreach (var alias in new[] { "--version", "-v", "version" }) Assert.AreEqual(version, Run(alias).Trim());
                    var help = Run("--help");
                    StringAssert.Contains(help, CommandName + " --version");
                    Run("validate --graph examples/v1/graph.json --plan examples/v1/plan.json", repo);
                    CommandTests.WriteTargetedSolution(root, "net10.0", false);
                    Run("capture Targets.sln --host dotnet --restore --property NuGetAudit=false --property UseSharedCompilation=false --max-cpu 1 --out captured");
                    var plan = Run("plan Targets.sln --manifest captured/capture.json --phase runtime --max-batch-size 4 --out planned --emit-sln");
                    StringAssert.Contains(plan, "4 observed");
                    Assert.IsTrue(File.Exists(Path.Combine(root, "planned", "report.html")));
                    Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(root, "planned", "sln"), "*.sln").Any());
                    var metadata = JObject.Parse(File.ReadAllText(Path.Combine(root, "planned", "run-metadata.json")));
                    Assert.AreEqual(version, (string)metadata["toolVersion"]);
                    if (OperatingSystem.IsWindows() && Toolset.TryFindVisualStudio() != null)
                    {
                        Assert.AreEqual(1, Directory.GetFiles(Path.Combine(toolPath, ".store"), WorkerName, SearchOption.AllDirectories).Length);
                        var probe = Run("probe tests/host/Web/Common.csproj", repo);
                        StringAssert.Contains(probe, "net472-host");
                        StringAssert.Contains(probe, @"WebApplications\Microsoft.WebApplication.targets");
                    }
                }
                finally
                {
                    CommandTests.RunProgram("dotnet", 0, $"tool uninstall {PackageId} --tool-path {CaptureRunner.Quote(toolPath)}", root);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static string InspectPackage(string path)
        {
            using var archive = ZipFile.OpenRead(path);
            ZipArchiveEntry Required(string name)
            {
                var entry = archive.GetEntry(name);
                Assert.IsNotNull(entry, "Package entry missing: " + name);
                return entry;
            }

            Required("README.md");
            Required(ToolFolder + CommandName + ".dll");
            Required(ToolFolder + "net472-host/" + WorkerName);
            Required(ToolFolder + "net472-host/" + WorkerName + ".config");
            var unexpected = archive.Entries.Where(entry => (entry.Name.StartsWith("Microsoft.Build", StringComparison.OrdinalIgnoreCase) &&
                entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !entry.Name.Equals("Microsoft.Build.Locator.dll", StringComparison.OrdinalIgnoreCase)) ||
                entry.Name.Equals("Microsoft.NET.StringTools.dll", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.AreEqual(0, unexpected.Length, string.Join(", ", unexpected.Select(entry => entry.FullName)));
            Assert.IsFalse(archive.Entries.Any(entry => entry.FullName.StartsWith(ToolFolder, StringComparison.Ordinal) &&
                entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && entry.Name != "DotnetToolSettings.xml"));
            using var settings = Required(ToolFolder + "DotnetToolSettings.xml").Open();
            var command = XDocument.Load(settings).Descendants("Command").Single();
            Assert.AreEqual(CommandName, (string)command.Attribute("Name"));
            Assert.AreEqual(CommandName + ".dll", (string)command.Attribute("EntryPoint"));
            using var nuspec = Required(PackageId + ".nuspec").Open();
            var metadata = XDocument.Load(nuspec).Root.Elements().Single(element => element.Name.LocalName == "metadata");
            string Metadata(string name) => metadata.Elements().Single(element => element.Name.LocalName == name).Value;
            Assert.AreEqual("Apache-2.0", Metadata("license"));
            Assert.AreEqual("README.md", Metadata("readme"));
            Assert.AreEqual(PackageId, Metadata("id"));
            return Metadata("version");
        }
    }
}
