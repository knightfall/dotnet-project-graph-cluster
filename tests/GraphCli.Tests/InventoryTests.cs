using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GraphCli.Tests
{
    [TestClass]
    public class InventoryTests
    {
        private static JObject Inventory(string root, string entry, params string[] configurations)
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, new JObject {
                    ["kind"] = "capture", ["schemaVersion"] = 1, ["repositoryRoot"] = root, ["entryPoint"] = entry,
                    ["captures"] = new JArray(configurations.Select(c => new JObject {
                        ["id"] = c, ["entryPoint"] = entry, ["configuration"] = c,
                        ["platform"] = entry.EndsWith(".sln") ? "Any CPU" : "AnyCPU"
                    }))
                }.ToString());
                return JObject.Parse(CommandTests.Run(0, $"inventory \"{Path.Combine(root, entry)}\" --manifest \"{path}\"", root, true));
            }
            finally { File.Delete(path); }
        }

        private static JToken Named(JObject inventory, string name) =>
            inventory["projects"].Single(p => (string)p["name"] == name);

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void SingleTargetSdkDependencyHasOneEvaluationAcrossInnerBuilds(bool recover)
        {
            var root = WriteFrameworkFixture(recover);
            try
            {
                var inventory = Inventory(root, "Mixed.sln", "Release");
                Assert.AreEqual(recover, inventory["diagnostics"].Any());
                var dependency = Named(inventory, "Library")["evaluations"].Single();
                Assert.AreEqual("netstandard2.0", (string)dependency["framework"]);
                Assert.IsNull(dependency["globalProperties"]["TargetFramework"]);
                var consumer = Named(inventory, "Consumer")["evaluations"];
                Assert.AreEqual(1, consumer.Count(e => (bool)e["outer"]));
                CollectionAssert.AreEquivalent(new[] { "net48", "netstandard2.0" },
                    consumer.Where(e => !(bool)e["outer"]).Select(e => (string)e["framework"]).ToArray());
                foreach (var reference in consumer.Where(e => !(bool)e["outer"]).SelectMany(e => e["references"])
                    .Where(r => (string)r["project"] == "library.csproj"))
                    Assert.AreEqual((string)dependency["id"], (string)reference["referencedEvaluations"].Single());
            }
            finally { Directory.Delete(root, true); }
        }

        [DataTestMethod]
        [DataRow("SetTargetFramework='TargetFramework=netstandard2.0'", "netstandard2.0")]
        [DataRow("AdditionalProperties='TargetFramework=netstandard2.0'", "netstandard2.0")]
        [DataRow("SetTargetFramework='TargetFramework=net48' GlobalPropertiesToRemove='targetFramework'", null)]
        public void RecoveryKeepsOnlyIntentionalFrameworkOverrides(string metadata, string expectedOverride)
        {
            var root = WriteFrameworkFixture(true);
            try
            {
                var consumerFile = Path.Combine(root, "Consumer.csproj");
                File.WriteAllText(consumerFile, File.ReadAllText(consumerFile)
                    .Replace("Include=\"Library.csproj\"", "Include=\"Library.csproj\" " + metadata));
                var inventory = Inventory(root, "Mixed.sln", "Release");
                var library = Named(inventory, "Library")["evaluations"].ToDictionary(e => (string)e["id"]);
                Assert.AreEqual(expectedOverride == null ? 1 : 2, library.Count);
                var consumerReferences = Named(inventory, "Consumer")["evaluations"].SelectMany(e => e["references"])
                    .Where(r => (string)r["project"] == "library.csproj").ToList();
                Assert.AreEqual(3, consumerReferences.Count);
                foreach (var reference in consumerReferences)
                {
                    var evaluation = library[(string)reference["referencedEvaluations"].Single()];
                    Assert.AreEqual(expectedOverride, (string)evaluation["globalProperties"]["TargetFramework"]);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void TargetedRebuildObservesSingleTargetSdkDependencyInRecovery()
        {
            var root = WriteFrameworkFixture(true);
            try
            {
                CommandTests.RunProgram("dotnet", 0, "restore Consumer.csproj -p:NuGetAudit=false", root);
                CommandTests.RunProgram("dotnet", 0,
                    "msbuild Mixed.sln /t:Consumer:Rebuild /p:Configuration=Release \"/p:Platform=Any CPU\" /bl:build.binlog /nr:false", root);
                File.WriteAllText(Path.Combine(root, "capture.json"), new JObject
                {
                    ["kind"] = "capture", ["schemaVersion"] = 1, ["repositoryRoot"] = ".", ["entryPoint"] = "Mixed.sln",
                    ["captures"] = new JArray(new JObject
                    {
                        ["id"] = "release", ["entryPoint"] = "Mixed.sln", ["configuration"] = "Release",
                        ["platform"] = "Any CPU", ["targets"] = new JArray("Consumer:Rebuild"), ["logPath"] = "build.binlog"
                    })
                }.ToString());
                var evidence = JObject.Parse(CommandTests.Run(0, "evidence Mixed.sln --manifest capture.json", root, true));
                Assert.AreEqual("matched", (string)evidence["captures"].Single()["status"]);
                var coverage = evidence["coverage"].Where(c => (string)c["project"] == "library.csproj").Single();
                Assert.AreEqual("observed", (string)coverage["status"], coverage.ToString());
                var consumer = evidence["coverage"].Where(c => (string)c["project"] == "consumer.csproj").ToList();
                Assert.AreEqual(2, consumer.Count);
                Assert.IsTrue(consumer.All(c => (string)c["status"] == "observed"), new JArray(consumer).ToString());
            }
            finally { Directory.Delete(root, true); }
        }

        private static string WriteFrameworkFixture(bool recover)
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "inventory-frameworks-" + Guid.NewGuid())).FullName;
            File.WriteAllText(Path.Combine(root, "Consumer.csproj"), @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup><TargetFrameworks>net48;netstandard2.0</TargetFrameworks></PropertyGroup>
  <ItemGroup><ProjectReference Include=""Library.csproj"" /></ItemGroup>
</Project>");
            File.WriteAllText(Path.Combine(root, "Library.csproj"), @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
</Project>");
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"), @"<Project>
  <PropertyGroup>
    <BaseIntermediateOutputPath>obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath>
    <BaseOutputPath>bin/$(MSBuildProjectName)/</BaseOutputPath>
    <DefaultItemExcludes>$(DefaultItemExcludes);obj/**;bin/**</DefaultItemExcludes>
  </PropertyGroup>
</Project>");
            File.WriteAllText(Path.Combine(root, "Marker.cs"), "public class Marker { }");
            var names = recover ? new[] { "Consumer", "Library", "Broken" } : new[] { "Consumer", "Library" };
            if (recover) File.WriteAllText(Path.Combine(root, "Broken.csproj"), @"<Project><Import Project=""Missing.targets"" /></Project>");
            var projects = names.ToDictionary(name => name, _ => Guid.NewGuid().ToString("B").ToUpperInvariant());
            var solution = new StringBuilder("Microsoft Visual Studio Solution File, Format Version 12.00\r\n");
            foreach (var name in names)
                solution.AppendLine($@"Project(""{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}"") = ""{name}"", ""{name}.csproj"", ""{projects[name]}""
EndProject");
            solution.AppendLine(@"Global
  GlobalSection(SolutionConfigurationPlatforms) = preSolution
    Release|Any CPU = Release|Any CPU
  EndGlobalSection
  GlobalSection(ProjectConfigurationPlatforms) = postSolution");
            foreach (var id in projects.Values)
            {
                solution.AppendLine($"    {id}.Release|Any CPU.ActiveCfg = Release|Any CPU");
                solution.AppendLine($"    {id}.Release|Any CPU.Build.0 = Release|Any CPU");
            }
            solution.AppendLine("  EndGlobalSection").AppendLine("EndGlobal");
            File.WriteAllText(Path.Combine(root, "Mixed.sln"), solution.ToString());
            return root;
        }

        [TestMethod]
        public void SolutionMatchesTheIndependentCommerceTable()
        {
            var root = ProjectPaths.Root(typeof(InventoryTests).Assembly.Location);
            var inventory = Inventory(root, "fixtures/Commerce/Commerce.sln", "Release", "Debug");
            Assert.AreEqual(14, inventory["projects"].Count());
            Assert.AreEqual(0, inventory["diagnostics"].Count());
            var contracts = Named(inventory,"Contracts");
            Assert.IsFalse((bool)contracts["solutionMember"]);
            Assert.IsTrue((bool)contracts["traversed"]);
            Assert.IsTrue(contracts["evaluations"].All(e => (string)e["configuration"] == "Debug"));

            var orders = Named(inventory, "Orders");
            var billingRefs = orders["evaluations"].SelectMany(e => e["references"].Where(r => ((string)r["project"])?.EndsWith("/billing.csproj") == true)
                .Select(r => new { Selection = (string)e["selection"], Ref = r })).ToList();
            Assert.AreEqual(1,billingRefs.Count);
            Assert.AreEqual("Release",billingRefs[0].Selection);
            StringAssert.EndsWith((string)billingRefs[0].Ref["source"], "releasereferences.props");
            Assert.AreEqual(1,billingRefs[0].Ref["referencedEvaluations"].Count());

            var model = Named(inventory,"Billing.Model");
            Assert.AreEqual(6,model["evaluations"].Count());
            var tests = Named(inventory,"Billing.Tests");
            Assert.IsTrue(tests["evaluations"].All(e => e["signals"].Any(s => (string)s["kind"] == "testDependency")));
            foreach (var reference in tests["evaluations"].SelectMany(e => e["references"]).Where(r => (string)r["project"] == (string)model["id"]))
            {
                var id = (string)reference["referencedEvaluations"].Single();
                Assert.AreEqual("net48",(string)model["evaluations"].Single(e => (string)e["id"] == id)["framework"]);
            }
            var wcf = Named(inventory,"WcfClient");
            Assert.IsFalse((bool)wcf["mappings"]["Debug"]["selected"]);
            Assert.IsTrue(wcf["evaluations"].Single()["signals"].Any(s => (string)s["value"] == "System.ServiceModel"));
            Assert.IsFalse(wcf["evaluations"].Single()["signals"].Any(s => (string)s["kind"] == "wcfHosting"));
            var requirement = inventory["solutionDependencies"].Single(r => (string)r["selection"] == "Release" && (string)r["consumer"] == (string)wcf["id"]);
            Assert.AreEqual((string)orders["id"], (string)requirement["prerequisite"]);
            StringAssert.Contains((string)requirement["source"], "ProjectDependencies");
        }

        [TestMethod]
        public void ProjectModeHasNoSolutionOnlyRequirement()
        {
            var root = ProjectPaths.Root(typeof(InventoryTests).Assembly.Location);
            var inventory = Inventory(root, "fixtures/Commerce/Clients/WcfClient/WcfClient.csproj", "Release");
            Assert.AreEqual(1,inventory["projects"].Count());
            Assert.AreEqual(0,inventory["solutionDependencies"].Count());
            StringAssert.Contains((string)inventory["consumerVisibility"], "project root");
        }

        [TestMethod]
        public void ChangedSolutionPlatformIsAppliedOnlyToItsMappedProject()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mapping-" + Guid.NewGuid())).FullName;
            try
            {
                var fixture = Path.Combine(ProjectPaths.Root(typeof(InventoryTests).Assembly.Location), "fixtures/Commerce");
                var solution = File.ReadAllText(Path.Combine(fixture, "Commerce.sln"));
                // Materialize tiny project files at the paths in the real solution mapping.
                foreach (var line in solution.Split('\n').Where(l => l.Contains(".csproj\"")))
                {
                    var relative = line.Split('"')[5];
                    var file = Path.Combine(root, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(file, "<Project />");
                }
                var changed = "{ACA91F59-1B45-493C-A39E-000000000008}.Release|Any CPU";
                solution = solution.Replace(changed + ".ActiveCfg = Release|Any CPU", changed + ".ActiveCfg = Release|x64")
                    .Replace(changed + ".Build.0 = Release|Any CPU", changed + ".Build.0 = Release|x64");
                File.WriteAllText(Path.Combine(root, "Changed.sln"), solution);
                var inventory = Inventory(root, "Changed.sln", "Release");
                Assert.AreEqual("x64", (string)Named(inventory,"WcfClient")["evaluations"].Single()["platform"]);
                Assert.IsTrue(inventory["projects"].Where(p => (string)p["name"] != "WcfClient")
                    .All(p => (string)p["evaluations"].Single()["platform"] == "AnyCPU"));
            }
            finally { Directory.Delete(root,true); }
        }

        [TestMethod]
        public void BrokenBranchPreservesOtherProjectsAndReferenceOverrides()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"inventory-" + Guid.NewGuid())).FullName;
            try
            {
                File.WriteAllText(Path.Combine(root,"Root.csproj"), @"<Project>
<ItemGroup><ProjectReference Include=""Broken.csproj""/><ProjectReference Include=""Healthy.csproj"" AdditionalProperties=""Flavor=blue"" ReferenceOutputAssembly=""false""/></ItemGroup></Project>");
                File.WriteAllText(Path.Combine(root,"Broken.csproj"), @"<Project><Import Project=""Missing.targets""/></Project>");
                File.WriteAllText(Path.Combine(root,"Healthy.csproj"), @"<Project><ItemGroup><Reference Include=""Microsoft.VisualStudio.TestPlatform""/></ItemGroup></Project>");
                var inventory = Inventory(root, "Root.csproj", "Debug");
                Assert.AreEqual(3,inventory["projects"].Count());
                var broken = Named(inventory,"Broken")["evaluations"].Single();
                StringAssert.Contains((string)broken["error"], "Missing.targets");
                var healthy = Named(inventory,"Healthy")["evaluations"].Single();
                Assert.AreEqual("blue",(string)healthy["globalProperties"]["Flavor"]);
                Assert.IsFalse(healthy["signals"].Any(s => (string)s["kind"] == "testDependency"));
                var reference = Named(inventory,"Root")["evaluations"].Single()["references"].Single(r => (string)r["project"] == "healthy.csproj");
                Assert.AreEqual("false",(string)reference["metadata"]["ReferenceOutputAssembly"]);
                Assert.AreEqual((string)healthy["id"], (string)reference["referencedEvaluations"].Single());
            }
            finally { Directory.Delete(root,true); }
        }
    }
}
