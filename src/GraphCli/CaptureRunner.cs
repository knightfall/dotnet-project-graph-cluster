using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Exceptions;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class CaptureRunner
    {
        public static readonly string[] OptionNames =
        {
            "--host", "--msbuild", "--dotnet", "--configuration", "--platform", "--selection", "--target",
            "--build-target", "--property", "--msbuild-arg", "--restore", "--restore-tool", "--nuget",
            "--max-cpu", "--verbosity", "--allow-failed-build"
        };

        private readonly Dictionary<string, List<string>> options;
        private readonly string entry, root, entryPoint;
        private readonly JObject manifest;
        private readonly JArray steps = new JArray();
        private readonly string[] imports;
        private string directory, checkout;
        private JObject toolchain;

        public CaptureRunner(string entry, Dictionary<string, List<string>> options, string importOption)
        {
            this.entry = entry;
            this.options = options;
            imports = Values(importOption);
            root = ProjectPaths.Root(entry);
            entryPoint = RelativeEntry(root, entry);
            manifest = new JObject
            {
                ["kind"] = "capture", ["schemaVersion"] = 1, ["repositoryRoot"] = root, ["entryPoint"] = entryPoint,
                ["captures"] = new JArray()
            };
            if (options.ContainsKey("--target") && !IsSolution)
                throw new ArgumentException("--target requires a solution input.");
            if (imports.Length > 0)
            {
                var conflicts = OptionNames.Where(key => key != "--target" && options.ContainsKey(key)).ToArray();
                if (conflicts.Length > 0)
                    throw new ArgumentException("Binlog import obtains build options from the logs. Remove " + string.Join(", ", conflicts) + ".");
            }
            else ValidateOptions();
        }

        private bool IsSolution => entry.EndsWith(".sln", StringComparison.OrdinalIgnoreCase);
        private string[] Values(string key) => options.TryGetValue(key, out var values) ? values.ToArray() : Array.Empty<string>();
        private string Value(string key, string fallback = null) => Values(key).SingleOrDefault() ?? fallback;

        private string Choice(string key, string fallback, params string[] choices)
        {
            var value = Value(key, fallback);
            if (!choices.Contains(value))
                throw new ArgumentException($"Use {key} {string.Join("|", choices)}.");
            return value;
        }

        private void ValidateOptions()
        {
            var host = Choice("--host", "auto", "auto", "msbuild", "dotnet");
            if (host == "dotnet" && options.ContainsKey("--msbuild") || host == "msbuild" && options.ContainsKey("--dotnet"))
                throw new ArgumentException("--msbuild/--dotnet conflicts with the selected --host.");
            if (host == "auto" && options.ContainsKey("--msbuild") && options.ContainsKey("--dotnet"))
                throw new ArgumentException("Specify one executable override with --host auto.");
            if (options.ContainsKey("--selection") && (options.ContainsKey("--configuration") || options.ContainsKey("--platform")))
                throw new ArgumentException("--selection cannot be combined with --configuration or --platform.");
            if (!int.TryParse(Value("--max-cpu", "4"), NumberStyles.None, CultureInfo.InvariantCulture, out var cpu) || cpu < 1)
                throw new ArgumentException("--max-cpu requires a positive integer.");
            Choice("--verbosity", "m", "q", "m", "n", "d", "diag");
            var restore = Choice("--restore-tool", "auto", "auto", "msbuild", "dotnet", "nuget");
            if (!options.ContainsKey("--restore") && (options.ContainsKey("--restore-tool") || options.ContainsKey("--nuget")))
                throw new ArgumentException("--restore-tool and --nuget require --restore.");
            if (options.ContainsKey("--nuget") && restore != "auto" && restore != "nuget")
                throw new ArgumentException("--nuget conflicts with the selected --restore-tool.");
            if (!Regex.IsMatch(Value("--build-target", "Rebuild"), @"^[^\s%$@;.,()':/\\]+$"))
                throw new ArgumentException("--build-target requires one MSBuild target name.");
            Properties();
            foreach (var arg in Values("--msbuild-arg"))
            {
                if (arg[0] != '-' && arg[0] != '/' || arg.StartsWith("@", StringComparison.Ordinal))
                    throw new ArgumentException("--msbuild-arg requires an MSBuild switch.");
                var name = arg.TrimStart('-', '/').Split(':', '=')[0];
                if (new[] { "bl", "binarylogger", "t", "target", "m", "maxcpucount", "nr", "nodereuse",
                    "v", "verbosity", "restore", "r" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"--msbuild-arg may not override managed switch '{arg}'.");
            }
        }

        private SortedDictionary<string, string> Properties()
        {
            var properties = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in Values("--property"))
            {
                var index = property.IndexOf('=');
                if (index < 1 || !Regex.IsMatch(property.Substring(0, index), @"^[A-Za-z_][A-Za-z0-9_.-]*$"))
                    throw new ArgumentException($"Malformed --property '{property}'. Expected Key=Value.");
                var key = property.Substring(0, index);
                if (key.Equals("Configuration", StringComparison.OrdinalIgnoreCase) || key.Equals("Platform", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Use the configuration and platform options instead of --property {key}.");
                if (properties.ContainsKey(key))
                    throw new ArgumentException($"Repeated --property '{key}'.");
                properties.Add(key, property.Substring(index + 1));
            }
            return properties;
        }

        public string Run(string destination)
        {
            directory = ReportExport.NewDestination(destination);
            // The .NET Framework CLI uses the installed MSBuild assemblies for solution and binlog metadata.
            Toolset.Register();
            var revision = imports.Length == 0 ? GitRevision(root) : null;
            if (revision != null && BuildEvidence.SourceMismatch(root, entry, revision, entireCheckout: true) != null)
                revision = null;
            if (imports.Length > 0)
                Import();
            else
                Build();
            if (revision != null && BuildEvidence.SourceMismatch(root, entry, revision, entireCheckout: true) == null)
                manifest["sourceRevision"] = revision;
            manifest["captureCheckout"] = checkout;
            manifest["toolchain"] = toolchain;
            var path = Path.Combine(directory, "capture.json");
            WriteJson(path, manifest);
            return path;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Build()
        {
            var solution = IsSolution ? SolutionFile.Parse(entry) : null;
            var selected = solution != null && options.ContainsKey("--target")
                ? Toolset.FindTargets(solution, root, Values("--target")) : Array.Empty<string>();
            var targetProjects = solution?.ProjectsInOrder.Where(p => p.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                && selected.Contains(ProjectPaths.Id(root, p.AbsolutePath))).ToArray() ?? Array.Empty<ProjectInSolution>();
            var relevant = RelevantProjects(entry, solution, targetProjects).ToArray();
            var properties = Properties();
            var host = SelectHost(Value("--host", "auto"), Value("--msbuild"), Value("--dotnet"), relevant);
            var selections = Selections(solution).ToArray();
            var target = Value("--build-target", "Rebuild");
            var targets = targetProjects.Length == 0 ? new[] { target } : targetProjects
                .Select(p => Toolset.TargetName(solution, p, target)).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            var restore = options.ContainsKey("--restore") ? RestoreHost(host, relevant) : null;
            CreateDestination();
            foreach (var selection in selections)
            {
                var id = NextId();
                if (restore != null)
                    Restore(restore, host, solution, targetProjects.Length == 0 ? targetProjects :
                        SolutionPrerequisites(solution, targetProjects).ToArray(), relevant, selection, properties);
                var path = Path.Combine(directory, id + ".binlog");
                var args = Arguments(selection, properties).Concat(new[] { "/t:" + string.Join(";", targets), "/bl:" + path });
                var exit = RunStep(id, host, entry, args);
                if (exit != 0 && !options.ContainsKey("--allow-failed-build"))
                    throw new InvalidDataException($"Build {id} exited {exit}. See capture diagnostics in '{directory}'.");
                AddLog(path, host, selection, targets);
            }
        }

        private void Import()
        {
            var files = imports.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var file in files)
                if (!file.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                    throw new ArgumentException($"Expected an existing .binlog at '{file}'.");
            CreateDestination();
            WriteJson(Path.Combine(directory, "steps.json"), steps);
            foreach (var file in files)
            {
                var copy = Path.Combine(directory, NextId() + ".binlog");
                File.Copy(file, copy);
                AddLog(copy, null, null, null);
            }
        }

        private void CreateDestination()
        {
            var parent = Directory.CreateDirectory(Path.GetDirectoryName(directory)).FullName;
            var staging = Directory.CreateDirectory(Path.Combine(parent, ".capture-" + Guid.NewGuid().ToString("N"))).FullName;
            try { Directory.Move(staging, directory); }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging); }
        }

        private string NextId() => "build-" + (manifest["captures"].Count() + 1).ToString("D2", CultureInfo.InvariantCulture);

        private void AddLog(string path, BuildHost host, Selection selection, string[] targets)
        {
            if (!File.Exists(path))
                throw new InvalidDataException($"MSBuild did not write '{path}'. See steps.json for diagnostics.");
            var capture = BuildCapture.Read(path, null);
            var execution = capture.Projects.FirstOrDefault();
            if (execution == null || capture.Succeeded == null)
                throw new InvalidDataException($"'{path}' is incomplete or has no MSBuild root project.");
            CheckEntry(execution.Path, host == null);
            var properties = new SortedDictionary<string, string>(execution.Properties, StringComparer.OrdinalIgnoreCase);
            var defaults = selection ?? DefaultSelection();
            string Effective(string key, string fallback) => properties.TryGetValue(key, out var global) ? global :
                execution.SelectionProperties.TryGetValue(key, out var evaluated) && !string.IsNullOrWhiteSpace(evaluated) ? evaluated : fallback;
            var configuration = Effective("Configuration", defaults.Configuration);
            var platform = Effective("Platform", defaults.Platform);
            if (selection != null && (!StringComparer.OrdinalIgnoreCase.Equals(configuration, selection.Configuration)
                || !StringComparer.OrdinalIgnoreCase.Equals(platform, selection.Platform)))
                throw new InvalidDataException("The build changed the requested configuration or platform.");
            var selectionDefaults = new JArray(new[] { "Configuration", "Platform" }.Where(key => !properties.ContainsKey(key)));
            var currentToolchain = Toolchain(capture, host);
            if (toolchain == null) toolchain = currentToolchain;
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                var row = new JObject
                {
                    ["id"] = Path.GetFileNameWithoutExtension(path), ["entryPoint"] = entryPoint,
                    ["configuration"] = configuration, ["platform"] = platform, ["logPath"] = Path.GetFileName(path),
                    ["sha256"] = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant(),
                    ["targets"] = new JArray(targets ?? execution.Targets.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)),
                    ["globalProperties"] = JObject.FromObject(properties)
                };
                if (selectionDefaults.Count > 0) row["implicitSelectionProperties"] = selectionDefaults;
                if (!JToken.DeepEquals(toolchain, currentToolchain)) row["toolchain"] = currentToolchain;
                ((JArray)manifest["captures"]).Add(row);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Selection DefaultSelection()
        {
            if (!IsSolution) return new Selection("Debug", "AnyCPU");
            var solution = SolutionFile.Parse(entry);
            var first = solution.SolutionConfigurations.FirstOrDefault(c =>
                StringComparer.OrdinalIgnoreCase.Equals(c.ConfigurationName, "Debug")) ?? solution.SolutionConfigurations.FirstOrDefault();
            if (first == null) throw new InvalidDataException("The solution has no configurations.");
            return new Selection(first.ConfigurationName, first.PlatformName);
        }

        private void CheckEntry(string loggedEntry, bool import)
        {
            var observed = loggedEntry.Replace('\\', '/');
            var relative = entryPoint.Replace('\\', '/');
            var original = root;
            if (!StringComparer.OrdinalIgnoreCase.Equals(observed, entry.Replace('\\', '/')))
            {
                if (!import || !observed.EndsWith("/" + relative, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Binlog entry '{loggedEntry}' does not match '{entry}' (including repository-relative path).");
                original = observed.Substring(0, observed.Length - relative.Length).TrimEnd('/');
            }
            if (checkout != null && !StringComparer.OrdinalIgnoreCase.Equals(checkout.Replace('\\', '/'), original.Replace('\\', '/')))
                throw new InvalidDataException("Capture selections must come from the same source checkout.");
            checkout = original;
        }

        private static JObject Toolchain(BuildCapture capture, BuildHost host)
        {
            var reportedPath = capture.Executable?.Replace('\\', '/');
            var sdkMatch = Regex.Match(reportedPath ?? "", @"/sdk/([^/]+)/MSBuild\.(?:dll|exe)$", RegexOptions.IgnoreCase);
            var sdk = host?.Kind == "dotnet" || sdkMatch.Success ||
                (reportedPath?.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ?? false);
            var kind = host?.Kind ?? (sdk ? "dotnet" : "msbuild");
            var result = new JObject { ["host"] = kind, ["msbuildPath"] = capture.Executable, ["version"] = capture.Version };
            if (sdk)
            {
                var sdkDirectory = Path.GetDirectoryName(reportedPath);
                result["sdkVersion"] = sdkMatch.Success ? sdkMatch.Groups[1].Value : Path.GetFileName(sdkDirectory);
                var dotnet = host?.Executable;
                if (dotnet == null && sdkMatch.Success)
                    dotnet = FindExecutable("dotnet", Path.GetDirectoryName(Path.GetDirectoryName(sdkDirectory)));
                if (dotnet != null) result["dotnetPath"] = dotnet;
                var architecture = ExecutableArchitecture(dotnet);
                if (architecture != null) result["architecture"] = architecture;
            }
            else
            {
                var architecture = ExecutableArchitecture(capture.Executable);
                if (architecture != null) result["architecture"] = architecture;
                if (host?.Instance != null)
                {
                    result["instance"] = host.Instance;
                    result["instanceVersion"] = host.InstanceVersion;
                }
            }
            return result;
        }

        private static string ExecutableArchitecture(string path)
        {
            if (!File.Exists(path)) return null;
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.BaseStream.Length < 64 || reader.ReadUInt16() != 0x5A4D) return null;
                reader.BaseStream.Position = 60;
                var offset = reader.ReadInt32();
                if (offset < 0 || offset > reader.BaseStream.Length - 6) return null;
                reader.BaseStream.Position = offset;
                if (reader.ReadUInt32() != 0x00004550) return null;
                switch (reader.ReadUInt16())
                {
                    case 0x8664: return "x64";
                    case 0x014C: return "x86";
                    case 0xAA64: return "arm64";
                    default: return null;
                }
            }
        }

        private IEnumerable<Selection> Selections(SolutionFile solution)
        {
            var requested = Values("--selection").Select(value =>
            {
                var pieces = value.Split('|');
                if (pieces.Length != 2 || pieces.Any(string.IsNullOrWhiteSpace))
                    throw new ArgumentException("--selection requires Configuration|Platform.");
                return new Selection(pieces[0].Trim(), pieces[1].Trim());
            }).ToArray();
            if (solution == null)
                return requested.Length == 0 ? new[] { new Selection(Value("--configuration", "Release"), Value("--platform", "AnyCPU")) }
                    : UniqueSelections(requested);
            var available = solution.SolutionConfigurations.Select(c => new Selection(c.ConfigurationName, c.PlatformName)).ToArray();
            if (requested.Length == 0)
            {
                var configuration = Value("--configuration", "Release");
                var platform = Value("--platform");
                var candidates = available.Where(c => StringComparer.OrdinalIgnoreCase.Equals(c.Configuration, configuration));
                var selection = candidates.FirstOrDefault(c => PlatformsMatch(c.Platform, platform ?? "Any CPU")) ??
                    (platform == null ? candidates.FirstOrDefault() : null);
                if (selection == null) throw MissingSelection(configuration + "|" + (platform ?? "*"));
                return new[] { selection };
            }
            return UniqueSelections(requested.Select(want => available.FirstOrDefault(c =>
                StringComparer.OrdinalIgnoreCase.Equals(c.Configuration, want.Configuration) && PlatformsMatch(c.Platform, want.Platform))
                ?? throw MissingSelection(want.ToString())));

            ArgumentException MissingSelection(string value) => new ArgumentException(
                $"Solution has no selection '{value}'. Available: {string.Join(", ", available.Select(c => c.ToString()))}.");
        }

        private static bool PlatformsMatch(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a.Replace(" ", ""), b.Replace(" ", ""));
        private static IEnumerable<Selection> UniqueSelections(IEnumerable<Selection> selections) =>
            selections.GroupBy(s => s.Configuration + "|" + s.Platform.Replace(" ", ""), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First()).OrderBy(s => s.ToString(), StringComparer.Ordinal);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IEnumerable<string> RelevantProjects(string input, SolutionFile solution, ProjectInSolution[] targets)
        {
            var projects = solution == null ? new[] { input } :
                SolutionPrerequisites(solution, targets.Length == 0 ? solution.ProjectsInOrder : targets).Select(p => p.AbsolutePath);
            return ReferencedProjects(projects);
        }

        internal static IEnumerable<string> ReferencedProjects(IEnumerable<string> projects)
        {
            var queue = new Queue<string>(projects);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (queue.Count > 0)
            {
                var path = queue.Dequeue();
                if (!visited.Add(path)) continue;
                yield return path;
                var project = ReadProjectForDiscovery(path);
                if (project == null) continue;
                foreach (var reference in project.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                {
                    var include = ((string)reference.Attribute("Include"))?.Replace('\\', Path.DirectorySeparatorChar);
                    if (include == null || !include.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                        include.IndexOfAny(new[] { '$', '@', '%', '*', '?', ';', ':' }) >= 0 ||
                        include.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                    try
                    {
                        if (!Path.IsPathRooted(include))
                            queue.Enqueue(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), include)));
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                    {
                        // Leave malformed project references to MSBuild's diagnostics.
                    }
                }
            }
        }

        private static IEnumerable<ProjectInSolution> SolutionPrerequisites(SolutionFile solution, IEnumerable<ProjectInSolution> roots)
        {
            var pending = new Queue<ProjectInSolution>(roots);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.Count > 0)
            {
                var project = pending.Dequeue();
                if (!seen.Add(project.ProjectGuid)) continue;
                if (project.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) yield return project;
                foreach (var dependency in project.Dependencies)
                    if (solution.ProjectsByGuid.TryGetValue(dependency, out var prerequisite)) pending.Enqueue(prerequisite);
            }
        }

        internal static bool IsSdkProject(string path)
        {
            var project = ReadProjectForDiscovery(path);
            return project != null && HasSdkDeclaration(project) && !project.Descendants().Any(e => e.Name.LocalName == "Import" &&
                Regex.IsMatch((string)e.Attribute("Project") ?? "", @"Microsoft\.(WebApplication|WebSite|CSharp|VisualBasic|Data\.Entity|Workflow)\.targets$", RegexOptions.IgnoreCase));
        }

        private static XElement ReadProjectForDiscovery(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                    return XDocument.Load(reader).Root;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException)
            {
                // Inventory will report the project error. Discovery can continue with healthy projects.
                return null;
            }
        }

        private static bool HasSdkDeclaration(XElement project)
        {
            bool Sdk(XElement e) => !string.IsNullOrWhiteSpace((string)e.Attribute("Sdk"));
            return Sdk(project) || project.Elements().Any(e => e.Name.LocalName == "Sdk" || e.Name.LocalName == "Import" && Sdk(e));
        }

        internal static IEnumerable<string> PackageReferenceProjects(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                var project = ReadProjectForDiscovery(path);
                if (project == null) continue;
                if (HasSdkDeclaration(project) || project.Descendants().Any(element => element.Name.LocalName == "PackageReference"
                    || element.Name.LocalName == "RestoreProjectStyle" &&
                    element.Value.Trim().Equals("PackageReference", StringComparison.OrdinalIgnoreCase)))
                    yield return path;
            }
        }

        private static BuildHost SelectHost(string host, string msbuild, string dotnet, string[] projects)
        {
            if (host == "auto")
            {
                if (msbuild != null) host = "msbuild";
                else if (dotnet != null) host = "dotnet";
                else if (projects.Any(p => !IsSdkProject(p))) host = "msbuild";
                else if (FindDotnet() != null) host = "dotnet";
                else host = "msbuild";
            }
            return host == "dotnet" ? Dotnet(dotnet) : VisualStudio(msbuild);
        }

        private static BuildHost VisualStudio(string path)
        {
            if (path != null) return new BuildHost("msbuild", RequireExecutable(path, "--msbuild"));
            var instance = Toolset.FindVisualStudio();
            return new BuildHost("msbuild", Toolset.VisualStudioExecutable(instance))
            {
                Instance = instance.Name, InstanceVersion = instance.Version.ToString()
            };
        }

        private static BuildHost Dotnet(string path) => new BuildHost("dotnet",
            path == null ? FindDotnet() ?? throw new FileNotFoundException("Install a .NET SDK or specify --dotnet.") : RequireExecutable(path, "--dotnet"));

        private static string FindDotnet() => FindExecutable("dotnet", Environment.GetEnvironmentVariable("DOTNET_ROOT")) ?? FindExecutable("dotnet");

        internal static string FindExecutable(string name, string folder = null)
        {
            var suffix = Path.DirectorySeparatorChar == '\\' ? ".exe" : "";
            var filename = name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name : name + suffix;
            var folders = folder == null ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator) : new[] { folder };
            foreach (var entry in folders)
            {
                var dir = entry.Trim();
                if (dir.Length >= 2 && dir[0] == '"' && dir[dir.Length - 1] == '"')
                    dir = dir.Substring(1, dir.Length - 2).Trim();
                if (string.IsNullOrWhiteSpace(dir) || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                var windowsSeparators = dir.Replace('/', '\\');
                if (windowsSeparators.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                try
                {
                    if (!Path.IsPathRooted(dir)) continue;
                    // Windows also considers drive-relative and current-drive paths rooted.
                    if (suffix.Length != 0 && Path.GetPathRoot(dir)?.Length != 3) continue;
                    var candidate = Path.GetFullPath(Path.Combine(dir, filename));
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    // Ignore invalid PATH entries and continue searching.
                }
            }
            return null;
        }

        private static string RequireExecutable(string path, string option) => File.Exists(path) ? Path.GetFullPath(path) :
            throw new FileNotFoundException($"No executable for {option} at '{path}'.");

        private BuildHost RestoreHost(BuildHost build, string[] projects)
        {
            var mode = Value("--restore-tool", "auto");
            var nuget = Value("--nuget");
            if (mode == "auto")
                mode = nuget != null || PackageConfigs(projects).Any() && FindExecutable("nuget") != null ? "nuget" : build.Kind;
            if (mode == "nuget")
                return new BuildHost(mode, nuget == null ? FindExecutable("nuget") ??
                    throw new FileNotFoundException("nuget.exe was not found. Specify --nuget.") : RequireExecutable(nuget, "--nuget"));
            return mode == build.Kind ? build : mode == "dotnet" ? Dotnet(Value("--dotnet")) : VisualStudio(Value("--msbuild"));
        }

        private static IEnumerable<string> PackageConfigs(IEnumerable<string> projects) => projects
            .Select(p => Path.Combine(Path.GetDirectoryName(p), "packages.config")).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string NugetSolutionDirectory(string project)
        {
            var projectDirectory = Path.GetDirectoryName(project);
            for (var directory = new DirectoryInfo(projectDirectory); directory != null; directory = directory.Parent)
            {
                FileInfo[] candidates;
                try { candidates = directory.GetFiles("*.sln"); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { break; }
                foreach (var solution in candidates.Where(file => file.Extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        if (SolutionFile.Parse(solution.FullName).ProjectsInOrder.Any(entry =>
                            entry.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                            StringComparer.OrdinalIgnoreCase.Equals(entry.AbsolutePath, project)))
                            return directory.FullName;
                    }
                    catch (Exception ex) when (ex is InvalidProjectFileException || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // An unreadable neighboring solution does not determine the packages directory.
                    }
                }
                var git = Path.Combine(directory.FullName, ".git");
                if (Directory.Exists(git) || File.Exists(git)) break;
            }
            return projectDirectory;
        }

        private void Restore(BuildHost host, BuildHost buildHost, SolutionFile solution, ProjectInSolution[] targeted,
            string[] relevant, Selection selection, SortedDictionary<string, string> properties)
        {
            if (host.Kind == "nuget")
            {
                if (targeted.Length == 0 && IsSolution)
                {
                    RestoreStep(host, entry, new[] { "-NonInteractive" });
                    return;
                }
                var configs = PackageConfigs(relevant).ToArray();
                var references = PackageReferenceProjects(relevant).ToArray();
                if (configs.Length == 0 && references.Length == 0)
                    throw new ArgumentException("No packages.config or PackageReference projects were found to restore.");
                if (configs.Length > 0)
                {
                    var solutionDirectory = IsSolution ? Path.GetDirectoryName(entry) : NugetSolutionDirectory(entry);
                    foreach (var config in configs)
                        RestoreStep(host, config, new[] { "-NonInteractive", "-SolutionDirectory", solutionDirectory });
                }
                foreach (var path in references)
                {
                    var mapped = solution?.ProjectsInOrder.FirstOrDefault(project => project.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        && StringComparer.OrdinalIgnoreCase.Equals(project.AbsolutePath, path));
                    RestoreStep(buildHost, path, Arguments(ProjectSelection(mapped, selection), properties));
                }
                return;
            }
            if (host.Kind == "msbuild" && PackageConfigs(relevant).Any())
                properties = MsbuildRestoreProperties(properties, Values("--msbuild-arg"));
            if (targeted.Length == 0)
                RestoreStep(host, entry, Arguments(selection, properties));
            else
                foreach (var project in targeted)
                    RestoreStep(host, project.AbsolutePath, Arguments(ProjectSelection(project, selection), properties));
        }

        internal static SortedDictionary<string, string> MsbuildRestoreProperties(SortedDictionary<string, string> properties,
            IEnumerable<string> arguments)
        {
            const string property = "RestorePackagesConfig";
            if (properties.ContainsKey(property) || arguments.Any(argument => Regex.IsMatch(argument,
                @"^[-/](?:p|property):(?:.*[,;])?\s*RestorePackagesConfig\s*=", RegexOptions.IgnoreCase)))
                return properties;
            return new SortedDictionary<string, string>(properties, properties.Comparer) { [property] = "true" };
        }

        private static Selection ProjectSelection(ProjectInSolution project, Selection solutionSelection) =>
            project != null && project.ProjectConfigurations.TryGetValue(solutionSelection.ToString(), out var config)
                ? new Selection(config.ConfigurationName, config.PlatformName) : solutionSelection;

        private void RestoreStep(BuildHost host, string path, IEnumerable<string> args)
        {
            if (host.Kind == "msbuild") args = args.Concat(new[] { "/t:Restore" });
            var exit = RunStep("restore", host, path, args, restore: true);
            if (exit != 0) throw new InvalidDataException($"Restore exited {exit}. See capture diagnostics in '{directory}'.");
        }

        private IEnumerable<string> Arguments(Selection selection, SortedDictionary<string, string> properties)
        {
            yield return "/p:Configuration=" + EscapeProperty(selection.Configuration);
            yield return "/p:Platform=" + EscapeProperty(selection.Platform);
            foreach (var pair in properties) yield return "/p:" + pair.Key + "=" + EscapeProperty(pair.Value);
            yield return "/nr:false";
            yield return "/v:" + Value("--verbosity", "m");
            var cpu = int.Parse(Value("--max-cpu", "4"), CultureInfo.InvariantCulture);
            if (cpu > 1) yield return "/m:" + cpu.ToString(CultureInfo.InvariantCulture);
            foreach (var arg in Values("--msbuild-arg")) yield return arg;
        }

        private static string EscapeProperty(string value) => value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C").Replace("\"", "%22");

        private int RunStep(string label, BuildHost host, string path, IEnumerable<string> switches, bool restore = false)
        {
            var args = new List<string>();
            if (host.Kind == "dotnet") args.Add(restore ? "restore" : "msbuild");
            if (host.Kind == "nuget") args.Add("restore");
            args.Add(path);
            args.AddRange(switches);
            var start = new ProcessStartInfo(host.Executable, string.Join(" ", args.Select(Quote)))
            {
                WorkingDirectory = Path.GetDirectoryName(entry), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (host.Kind == "dotnet")
            {
                start.EnvironmentVariables.Remove("MSBUILD_EXE_PATH");
                start.EnvironmentVariables.Remove("VisualStudioVersion");
            }
            var timer = Stopwatch.StartNew();
            using (var process = Process.Start(start))
            {
                process.OutputDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                long peak = 0;
                while (!process.WaitForExit(100))
                {
                    try
                    {
                        process.Refresh();
                        peak = Math.Max(peak, process.PeakWorkingSet64);
                    }
                    catch (InvalidOperationException) { } // Short-lived processes can exit between sampling and reading.
                }
                process.WaitForExit();
                try { peak = Math.Max(peak, process.PeakWorkingSet64); }
                catch (InvalidOperationException) { }
                steps.Add(new JObject
                {
                    ["step"] = label, ["executable"] = host.Executable, ["arguments"] = new JArray(args),
                    ["exit"] = process.ExitCode, ["elapsedSeconds"] = timer.Elapsed.TotalSeconds, ["sampledParentPeakBytes"] = peak
                });
                WriteJson(Path.Combine(directory, "steps.json"), steps);
                return process.ExitCode;
            }
        }

        internal static string Quote(string argument)
        {
            if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"')) return argument;
            return "\"" + Regex.Replace(argument, "(\\\\*)(\"|$)", match => match.Value.Length == 0 ? "" :
                new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Length > 0 ? 1 : 0)) + match.Groups[2].Value) + "\"";
        }

        internal static string RelativeEntry(string root, string path) => Uri.UnescapeDataString(
            new Uri(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).MakeRelativeUri(new Uri(path)).ToString());

        internal static string GitRevision(string root)
        {
            if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return null;
            var executable = FindExecutable("git");
            if (executable == null) return null;
            try
            {
                using (var git = Process.Start(new ProcessStartInfo(executable, "-C " + Quote(root) + " rev-parse HEAD")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                }))
                {
                    var error = git.StandardError.ReadToEndAsync();
                    var revision = git.StandardOutput.ReadToEnd().Trim();
                    git.WaitForExit();
                    error.GetAwaiter().GetResult();
                    return git.ExitCode == 0 && Regex.IsMatch(revision, "^[a-f0-9]{40}$") ? revision : null;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        private static void WriteJson(string path, JToken value) => File.WriteAllText(path, value.ToString() + "\n");

        private sealed class Selection
        {
            public readonly string Configuration, Platform;
            public Selection(string configuration, string platform) { Configuration = configuration; Platform = platform; }
            public override string ToString() => Configuration + "|" + Platform;
        }

        private sealed class BuildHost
        {
            public readonly string Kind, Executable;
            public string Instance, InstanceVersion;
            public BuildHost(string kind, string executable) { Kind = kind; Executable = executable; }
        }
    }
}
