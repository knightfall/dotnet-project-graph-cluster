using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class SolutionSplitOptions
    {
        public static readonly string[] Names = { "--emit-sln", "--emit-slnx", "--sln-group", "--sln-scope", "--sln-path-base",
            "--sln-prefix", "--sln-flatten-folders", "--sln-exclude-tests" };
        public string[] Formats, Groups;
        public string Scope, PathBase, Prefix;
        public bool FlattenFolders, ExcludeTests;

        public static SolutionSplitOptions Read(Dictionary<string, List<string>> options, bool hasOutput)
        {
            var formats = new[] { "sln", "slnx" }.Where(format => options.ContainsKey("--emit-" + format)).ToArray();
            if (formats.Length == 0)
            {
                if (Names.Skip(2).Any(options.ContainsKey))
                    throw new ArgumentException("--sln-* options require --emit-sln or --emit-slnx.");
                return null;
            }
            if (!hasOutput) throw new ArgumentException("Split solutions require plan or validate --out.");
            string Option(string key, string fallback = null) => options.TryGetValue(key, out var value) ? value.Single() : fallback;
            var groups = options.TryGetValue("--sln-group", out var groupOptions)
                ? groupOptions.SelectMany(value => value.Split(',')).Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray()
                : new[] { "batch" };
            if (groups.Any(g => g != "batch" && g != "wave" && g != "cone"))
                throw new ArgumentException("Use --sln-group batch, wave, or cone.");
            var scope = Option("--sln-scope", "closure");
            if (scope != "closure" && scope != "members")
                throw new ArgumentException("Use --sln-scope closure or members.");
            var pathBase = Option("--sln-path-base");
            return new SolutionSplitOptions
            {
                Formats = formats, Groups = groups, Scope = scope, PathBase = pathBase == null ? null : Path.GetFullPath(pathBase),
                Prefix = Option("--sln-prefix", ""), FlattenFolders = options.ContainsKey("--sln-flatten-folders"),
                ExcludeTests = options.ContainsKey("--sln-exclude-tests")
            };
        }
    }

    internal sealed class SplitSolutionFile
    {
        public string Kind, Id, Format, Filename;
        public bool RequiresDesktopMSBuild;
        public string Path => Format + "/" + Filename;
        public string Command => RequiresDesktopMSBuild ? "MSBuild.exe " + Path + " /t:Build" : "dotnet build " + Path;
    }

    internal static class SolutionSplitExport
    {
        private const string FolderType = "{2150E333-8FDC-42A3-9474-1A3956D46DE8}";
        private const string SdkType = "{9A19103F-16F7-4668-BE54-9A1E7A4F7556}";
        private const string ClassicType = "{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}";
        private static readonly StringComparer GuidComparer = StringComparer.OrdinalIgnoreCase;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static IReadOnlyList<SplitSolutionFile> Write(string staging, string destination, SolutionFilterExport.Source source,
            SolutionSplitOptions options, JObject snapshot, PlanGraph graph, PlanValidation plan)
        {
            var rows = ((JArray)snapshot["projects"]).ToDictionary(p => (string)p["id"], StringComparer.Ordinal);
            var original = new OriginalSolution(source, snapshot["contexts"] as JArray ?? new JArray(), rows);
            var invocations = SolutionFilterExport.BuildInvocations(snapshot, graph);
            var groups = Groups(options, plan).ToArray();
            var exports = new List<SplitSolutionFile>();
            var warned = new HashSet<(string Kind, string Id)>();

            foreach (var format in options.Formats)
            {
                var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var folder = Directory.CreateDirectory(Path.Combine(staging, format)).FullName;
                var pathBase = options.PathBase ?? Path.Combine(destination, format);
                var index = new List<string[]>();
                foreach (var group in groups)
                {
                    var members = group.Members.Where(id => !options.ExcludeTests || !IsTest(rows[id])).ToArray();
                    var closure = graph.Graph.Walk(members, reverse: true).Keys.ToArray();
                    var wanted = (options.Scope == "closure" ? closure : members)
                        .Where(id => !options.ExcludeTests || !IsTest(rows[id])).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                    var included = wanted.Select(id => original.Project(id, source.Root)).Where(p => p != null).ToArray();
                    var folders = options.FlattenFolders ? Array.Empty<ProjectInSolution>() : original.Folders(included).ToArray();
                    var includedIds = new HashSet<string>(included.Select(p => p.Id), StringComparer.Ordinal);
                    var skipped = wanted.Where(id => !includedIds.Contains(id)).ToArray();
                    var roots = included.Where(p => p.Original == null || p.Original.ProjectConfigurations.Values.Any(c => c.IncludeInBuild))
                        .Select(p => p.Id);
                    var covered = invocations.Walk(roots, reverse: true);
                    var directBuild = members.Where(id => !covered.ContainsKey(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                    var created = new SplitSolutionFile { Kind = group.Kind, Id = group.Id, Format = format,
                        RequiresDesktopMSBuild = included.Any(project => !project.IsSdk),
                        Filename = SolutionFilterExport.UniqueFilename(options.Prefix + group.Id, "." + format, available) };
                    if (warned.Add((group.Kind, group.Id)))
                    {
                        if (skipped.Length > 0)
                            Console.Error.WriteLine($"Split solution {group.Kind} '{group.Id}' skips unresolved C# projects: {string.Join(", ", skipped)}.");
                        if (directBuild.Length > 0)
                            Console.Error.WriteLine($"Split solution {group.Kind} '{group.Id}' requires direct project builds for: {string.Join(", ", directBuild)}.");
                    }
                    var projects = included.Select(project => new SplitProject(project, pathBase)).ToArray();
                    var file = Path.Combine(folder, created.Filename);
                    if (format == "sln") WriteSln(file, original, projects, folders);
                    else WriteSlnx(file, original, projects, folders);
                    exports.Add(created);
                    index.Add(new[] { group.Kind, group.Id, created.Filename, options.Scope, Number(members.Length),
                        Number(included.Length), Number(included.Count(p => p.Original == null)),
                        Number(closure.Count(id => !members.Contains(id) && !includedIds.Contains(id))),
                        string.Join(", ", directBuild), options.PathBase ?? ".", string.Join(", ", skipped) });
                }
                ReportExport.Csv(folder, "index.csv", new[] { "GroupKind", "GroupId", "SolutionFile", "Scope", "MemberCount",
                    "IncludedProjectCount", "AddedNonSolutionProjects", "ExternalPrerequisiteCount",
                    "MembersRequiringDirectBuild", "PathBase", "SkippedProjects" }, index);
            }
            return exports;
        }

        private static bool IsTest(JToken project) => PlanGraph.Value(project["test"]?["role"]) == "test" ||
            PlanGraph.Value(project["disposition"]) == "test";

        private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

        private static IEnumerable<(string Kind, string Id, string[] Members)> Groups(SolutionSplitOptions options, PlanValidation plan)
        {
            // Allocate fixed cone and wave names before edited batch IDs that might use the same filename.
            if (options.Groups.Contains("cone"))
                yield return ("cone", "scope", plan.Assignments.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray());
            if (options.Groups.Contains("wave"))
                foreach (var wave in plan.Assignments.GroupBy(p => plan.Waves[p.Value.Id]).OrderBy(g => g.Key))
                    yield return ("wave", "wave-" + wave.Key.ToString("D2", CultureInfo.InvariantCulture),
                        wave.Select(p => p.Key).OrderBy(id => id, StringComparer.Ordinal).ToArray());
            if (options.Groups.Contains("batch"))
                foreach (var batch in plan.Assignments.GroupBy(p => p.Value.Id, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                    yield return ("batch", batch.Key, batch.OrderBy(p => p.Value.Position).Select(p => p.Key).ToArray());
        }

        private static void WriteSln(string file, OriginalSolution original, SplitProject[] projects, ProjectInSolution[] folders)
        {
            var text = new StringBuilder();
            void Line(string value = "") => text.Append(value).Append("\r\n");
            void Project(string type, string name, string path, string guid)
            {
                if (name.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 || path.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                    throw new InvalidDataException($"Project '{name}' has a name or path that cannot be represented in a .sln file.");
                Line($"Project(\"{type}\") = \"{name}\", \"{path}\", \"{guid}\"");
            }
            Line();
            Line("Microsoft Visual Studio Solution File, Format Version 12.00");
            Line("# Visual Studio Version 17");
            foreach (var folder in folders)
            {
                Project(FolderType, folder.ProjectName, folder.ProjectName, folder.ProjectGuid);
                Line("EndProject");
            }
            var included = new HashSet<string>(projects.Select(p => p.Guid), GuidComparer);
            foreach (var project in projects)
            {
                Project(project.Type, project.Name, project.Path, project.Guid);
                var dependencies = project.Dependencies.Where(included.Contains).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (dependencies.Length > 0)
                {
                    Line("\tProjectSection(ProjectDependencies) = postProject");
                    foreach (var id in dependencies) Line($"\t\t{id} = {id}");
                    Line("\tEndProjectSection");
                }
                Line("EndProject");
            }
            Line("Global");
            Line("\tGlobalSection(SolutionConfigurationPlatforms) = preSolution");
            foreach (var configuration in original.Configurations)
            {
                var expected = ClassicConfiguration(configuration.ConfigurationName, configuration.PlatformName);
                if (!StringComparer.Ordinal.Equals(configuration.FullName, expected))
                    throw new InvalidDataException("A solution configuration has a full name that cannot be represented in a .sln file.");
                Line($"\t\t{configuration.FullName} = {configuration.FullName}");
            }
            Line("\tEndGlobalSection");
            Line("\tGlobalSection(ProjectConfigurationPlatforms) = postSolution");
            foreach (var row in projects.SelectMany(p => original.ProjectConfigurations(p.Project)).OrderBy(x => x, StringComparer.Ordinal))
                Line("\t\t" + row);
            Line("\tEndGlobalSection");
            Line("\tGlobalSection(SolutionProperties) = preSolution");
            Line("\t\tHideSolutionNode = FALSE");
            Line("\tEndGlobalSection");
            if (folders.Length > 0)
            {
                Line("\tGlobalSection(NestedProjects) = preSolution");
                var nested = folders.Select(f => (f.ProjectGuid, f.ParentProjectGuid))
                    .Concat(projects.Select(p => (p.Guid, p.Parent))).Where(pair => pair.Item2 != null);
                foreach (var pair in nested.OrderBy(pair => pair.Item1, StringComparer.Ordinal))
                    Line($"\t\t{pair.Item1} = {pair.Item2}");
                Line("\tEndGlobalSection");
            }
            Line("EndGlobal");
            File.WriteAllText(file, text.ToString(), new UTF8Encoding(true));
        }

        private static string ClassicConfiguration(string configuration, string platform)
        {
            var invalid = new[] { '\r', '\n', '|', '"', '=' };
            if (configuration.IndexOfAny(invalid) >= 0 || platform.IndexOfAny(invalid) >= 0)
                throw new InvalidDataException("A configuration or platform name cannot be represented in a .sln file.");
            return configuration + "|" + platform;
        }

        private static void WriteSlnx(string file, OriginalSolution original, SplitProject[] projects, ProjectInSolution[] folders)
        {
            var projectPaths = projects.ToDictionary(p => p.Guid, p => p.Path.Replace('\\', '/'), GuidComparer);
            var folderNames = folders.ToDictionary(f => f.ProjectGuid, f => original.FolderName(f), GuidComparer);
            var folderElements = folderNames.OrderBy(f => f.Value, StringComparer.Ordinal).ToDictionary(f => f.Key,
                f => new XElement("Folder", new XAttribute("Name", f.Value)), GuidComparer);
            var configurations = new XElement("Configurations");
            var buildTypes = original.Configurations.Select(config => config.ConfigurationName).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var platforms = original.Configurations.Select(config => config.PlatformName).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!buildTypes.SequenceEqual(new[] { "Debug", "Release" }))
                configurations.Add(buildTypes.Select(name => new XElement("BuildType", new XAttribute("Name", name))));
            if (!platforms.SequenceEqual(new[] { "Any CPU" }))
                configurations.Add(platforms.Select(name => new XElement("Platform", new XAttribute("Name", name))));
            var root = new XElement("Solution");
            if (configurations.HasElements) root.Add(configurations);
            root.Add(folderElements.Values.OrderBy(f => (string)f.Attribute("Name"), StringComparer.Ordinal));
            foreach (var project in projects)
            {
                var element = new XElement("Project", new XAttribute("Path", projectPaths[project.Guid]));
                foreach (var dependency in project.Dependencies.Where(projectPaths.ContainsKey).Select(id => projectPaths[id])
                    .OrderBy(path => path, StringComparer.Ordinal))
                    element.Add(new XElement("BuildDependency", new XAttribute("Project", dependency)));
                foreach (var buildType in buildTypes)
                foreach (var platform in platforms)
                {
                    var selection = buildType + "|" + platform;
                    var available = original.Configurations.Any(config => config.FullName == selection);
                    var cfg = project.Project.Original;
                    ProjectConfigurationInSolution mapping = null;
                    if (cfg != null) cfg.ProjectConfigurations.TryGetValue(selection, out mapping);
                    (string Configuration, string Platform) added = cfg == null
                        ? original.AddedConfiguration(project.Project.Id, buildType, platform) : default;
                    XElement Rule(string name, string value) => new XElement(name, new XAttribute("Solution", selection), new XAttribute("Project", value));
                    var mappedConfiguration = mapping?.ConfigurationName ?? added.Configuration;
                    if (mappedConfiguration != null && mappedConfiguration != buildType)
                        element.Add(Rule("BuildType", mappedConfiguration));
                    var mappedPlatform = mapping?.PlatformName ?? added.Platform ?? platform;
                    if (mappedPlatform.Replace(" ", "") != platform.Replace(" ", ""))
                        element.Add(Rule("Platform", mappedPlatform));
                    if (!available || cfg != null && mapping?.IncludeInBuild != true) element.Add(Rule("Build", "false"));
                    if (original.Deploys(project.Guid, selection)) element.Add(Rule("Deploy", "true"));
                }
                var container = project.Parent != null && folderElements.TryGetValue(project.Parent, out var folder) ? folder : root;
                container.Add(element);
            }
            File.WriteAllText(file, root.ToString() + "\n", new UTF8Encoding(false));
        }

        private sealed class OriginalSolution
        {
            private readonly SolutionFile solution;
            private readonly Dictionary<string, ProjectInSolution> byId = new Dictionary<string, ProjectInSolution>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> types = new Dictionary<string, string>(GuidComparer);
            private readonly ILookup<string, string> mappings;
            private readonly JArray captureSelections;
            private readonly Dictionary<string, JToken[]> projectContexts;
            public readonly (string ConfigurationName, string PlatformName, string FullName)[] Configurations;
            private readonly Dictionary<string, SourceProject> records = new Dictionary<string, SourceProject>(StringComparer.Ordinal);

            public OriginalSolution(SolutionFilterExport.Source source, JArray contexts, IReadOnlyDictionary<string, JToken> projects)
            {
                captureSelections = source.CaptureSelections;
                var byContextId = contexts.ToDictionary(context => (string)context["id"], StringComparer.Ordinal);
                projectContexts = projects.ToDictionary(project => project.Key, project =>
                    (project.Value["contexts"] as JArray ?? new JArray()).Values<string>().Where(byContextId.ContainsKey)
                    .Select(id => byContextId[id]).Where(context => (bool?)context["outer"] != true &&
                        !string.IsNullOrWhiteSpace((string)context["configuration"]) &&
                        !string.IsNullOrWhiteSpace((string)context["platform"])).ToArray(), StringComparer.Ordinal);
                var lines = Array.Empty<string>();
                if (source.Entry.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                {
                    solution = SolutionFile.Parse(source.Entry);
                    foreach (var entry in solution.ProjectsInOrder.Where(p => p.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                        byId.Add(ProjectPaths.Id(source.Root, entry.AbsolutePath), entry);
                    lines = File.ReadAllLines(source.Entry);
                }
                Configurations = solution?.SolutionConfigurations.OrderBy(config => config.FullName, StringComparer.Ordinal)
                    .Select(config => (config.ConfigurationName, config.PlatformName, config.FullName)).ToArray()
                    ?? new[] { ("Debug", "Any CPU", "Debug|Any CPU"), ("Release", "Any CPU", "Release|Any CPU") };
                var projectMappings = new List<(string Guid, string Line)>();
                var insideMappings = false;
                foreach (var line in lines.Select(line => line.Trim()))
                {
                    var declaration = Regex.Match(line, "^Project\\s*\\(\\s*\"(?<type>\\{[^}]+\\})\"\\s*\\).*?,\\s*\"(?<id>\\{[^}]+\\})\"\\s*$");
                    if (declaration.Success) types[declaration.Groups["id"].Value] = declaration.Groups["type"].Value;
                    var mapping = Regex.Match(line, @"^(?<id>\{[^}]+\})\..+\.(?:ActiveCfg|Build\.0|Deploy\.0)\s*=");
                    if (insideMappings && mapping.Success) projectMappings.Add((mapping.Groups["id"].Value, line));
                    if (line.StartsWith("GlobalSection(ProjectConfigurationPlatforms)", StringComparison.OrdinalIgnoreCase)) insideMappings = true;
                    if (line.Equals("EndGlobalSection", StringComparison.OrdinalIgnoreCase)) insideMappings = false;
                }
                mappings = projectMappings.ToLookup(row => row.Guid, row => row.Line, GuidComparer);
            }

            public SourceProject Project(string id, string root)
            {
                if (records.TryGetValue(id, out var result)) return result;
                byId.TryGetValue(id, out var original);
                var path = original?.AbsolutePath;
                if (path == null && id.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                    !id.StartsWith("external:", StringComparison.OrdinalIgnoreCase) && !Path.IsPathRooted(id))
                    path = SolutionFilterExport.FindSourcePath(root, id);
                if (path != null && File.Exists(path))
                {
                    var isSdk = CaptureRunner.IsSdkProject(path);
                    string savedType = null;
                    if (original != null) types.TryGetValue(original.ProjectGuid, out savedType);
                    result = new SourceProject { Id = id, Path = path, Original = original, Guid = original?.ProjectGuid ?? StableGuid(id),
                        Type = savedType ?? (isSdk ? SdkType : ClassicType), IsSdk = isSdk };
                }
                records.Add(id, result);
                return result;
            }

            public IEnumerable<ProjectInSolution> Folders(IEnumerable<SourceProject> projects)
            {
                var folders = new Dictionary<string, ProjectInSolution>(GuidComparer);
                foreach (var project in projects)
                    for (var parent = project.Original?.ParentProjectGuid; parent != null && !folders.ContainsKey(parent);)
                    {
                        var folder = solution.ProjectsByGuid[parent];
                        folders.Add(parent, folder);
                        parent = folder.ParentProjectGuid;
                    }
                return folders.Values.OrderBy(FolderName, StringComparer.Ordinal);
            }

            public string FolderName(ProjectInSolution folder) => folder.ParentProjectGuid == null ? "/" + folder.ProjectName + "/" :
                FolderName(solution.ProjectsByGuid[folder.ParentProjectGuid]) + folder.ProjectName + "/";

            public IEnumerable<string> ProjectConfigurations(SourceProject project)
            {
                if (project.Original != null) return mappings[project.Guid];
                return Configurations.SelectMany(configuration =>
                {
                    var (name, platform) = AddedConfiguration(project.Id, configuration.ConfigurationName, configuration.PlatformName);
                    var prefix = $"{project.Guid}.{configuration.FullName}";
                    var mapping = ClassicConfiguration(name, platform);
                    return new[] { $"{prefix}.ActiveCfg = {mapping}", $"{prefix}.Build.0 = {mapping}" };
                });
            }

            public (string Configuration, string Platform) AddedConfiguration(string project, string configuration, string platform)
            {
                bool SamePlatform(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a?.Replace(" ", ""), b?.Replace(" ", ""));
                var selections = new HashSet<string>(captureSelections.Where(selection =>
                    StringComparer.OrdinalIgnoreCase.Equals((string)selection["configuration"], configuration) &&
                    SamePlatform((string)selection["platform"], platform)).Select(selection => (string)selection["id"]), StringComparer.Ordinal);
                var context = projectContexts[project]
                    .OrderByDescending(candidate => selections.Contains((string)candidate["selection"]))
                    .ThenByDescending(candidate => StringComparer.OrdinalIgnoreCase.Equals((string)candidate["configuration"], configuration))
                    .ThenByDescending(candidate => SamePlatform((string)candidate["platform"], platform))
                    .ThenBy(candidate => (string)candidate["selection"], StringComparer.Ordinal)
                    .ThenBy(candidate => (string)candidate["id"], StringComparer.Ordinal).FirstOrDefault();
                var mappedPlatform = (string)context?["platform"] ?? "Any CPU";
                return ((string)context?["configuration"] ?? configuration, SamePlatform(mappedPlatform, "Any CPU") ? "Any CPU" : mappedPlatform);
            }

            public bool Deploys(string projectGuid, string selection) => mappings[projectGuid].Any(line =>
                line.StartsWith(projectGuid + "." + selection + ".Deploy.0", StringComparison.OrdinalIgnoreCase));
        }

        private static string StableGuid(string id)
        {
            byte[] bytes;
            using (var sha = SHA256.Create()) bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(id)).Take(16).ToArray();
            bytes[7] = (byte)((bytes[7] & 0x0f) | 0x80); // RFC 9562 application-defined UUID.
            bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
            return new Guid(bytes).ToString("B").ToUpperInvariant();
        }

        private sealed class SourceProject
        {
            public string Id, Path, Guid, Type;
            public bool IsSdk;
            public ProjectInSolution Original;
        }

        private sealed class SplitProject
        {
            public readonly SourceProject Project;
            public readonly string Path;
            public SplitProject(SourceProject project, string pathBase)
            {
                Project = project;
                Path = SolutionFilterExport.RelativePath(pathBase, project.Path);
            }

            public string Guid => Project.Guid;
            public string Type => Project.Type;
            public string Name => Project.Original?.ProjectName ?? System.IO.Path.GetFileNameWithoutExtension(Project.Path);
            public string Parent => Project.Original?.ParentProjectGuid;
            public IEnumerable<string> Dependencies => Project.Original?.Dependencies ?? Array.Empty<string>();
        }
    }
}
