using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Locator;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal static class Toolset
    {
        private static string banner;

#if NETFRAMEWORK
        public static string RegisterDesktop(string explicitExecutable = null)
        {
            if (banner != null) return banner;
            if (!Environment.Is64BitProcess)
                throw new InvalidOperationException("Run the x64 CLI for full-framework MSBuild.");
            var install = explicitExecutable == null ? FindVisualStudio() : DesktopToolset.FromPath(explicitExecutable);
            var bin = Path.GetDirectoryName(install.Executable);
            var nuget = install.Root == null ? null : Path.Combine(install.Root, @"Common7\IDE\CommonExtensions\Microsoft\NuGet");
            var fileVersion = FileVersionInfo.GetVersionInfo(install.Executable);
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", install.Executable);
            Environment.SetEnvironmentVariable("VisualStudioVersion", install.Version.Major + ".0");
            MSBuildLocator.RegisterMSBuildPath(Directory.Exists(nuget) ? new[] { bin, nuget } : new[] { bin });
            return banner = $"{install.Name} {install.Version}, MSBuild {fileVersion.FileVersion}, x64, {install.Executable}";
        }
#else
        private static Dictionary<string, string> inheritedEnvironment;

        public static string RegisterSdk(string workingDirectory = null)
        {
            if (!TryRegisterSdk(workingDirectory, out var error)) throw new InvalidOperationException(error);
            return banner;
        }

        public static bool TryRegisterSdk(string workingDirectory, out string error)
        {
            error = null;
            if (banner != null) return true;
            var query = new VisualStudioInstanceQueryOptions { DiscoveryTypes = DiscoveryType.DotNetSdk };
            if (workingDirectory != null) query.WorkingDirectory = workingDirectory;
            VisualStudioInstance instance;
            var help = $"Install a .NET SDK compatible with runtime {Environment.Version.Major} and the input's global.json.";
            try
            {
                // Locator emits the SDK selected by hostfxr/global.json first.
                instance = MSBuildLocator.QueryVisualStudioInstances(query)
                    .FirstOrDefault(candidate => candidate.Version.Major <= Environment.Version.Major);
            }
            catch (InvalidOperationException ex)
            {
                error = help + " " + ex.Message;
                return false;
            }
            if (instance == null)
            {
                error = help;
                return false;
            }
            inheritedEnvironment = new[] { "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath" }
                .ToDictionary(name => name, Environment.GetEnvironmentVariable);
            MSBuildLocator.RegisterInstance(instance);
            var file = Path.Combine(instance.MSBuildPath, "MSBuild.dll");
            banner = $".NET SDK {instance.Version}, MSBuild {FileVersionInfo.GetVersionInfo(file).FileVersion}, {file}";
            return true;
        }

        public static void RestoreChildEnvironment(ProcessStartInfo start)
        {
            if (inheritedEnvironment == null) return;
            foreach (var pair in inheritedEnvironment)
                if (pair.Value == null) start.Environment.Remove(pair.Key);
                else start.Environment[pair.Key] = pair.Value;
        }
#endif

        public static DesktopToolset FindVisualStudio()
        {
            return TryFindVisualStudio() ??
                throw new InvalidOperationException("Install VS 2022 17.14+ or compatible Build Tools with the web build workload. Check GRAPH_VS_INSTANCE or specify --msbuild.");
        }

        public static DesktopToolset TryFindVisualStudio()
        {
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                return null;
            var requested = Environment.GetEnvironmentVariable("GRAPH_VS_INSTANCE");
#if NETFRAMEWORK
            var candidates = MSBuildLocator.QueryVisualStudioInstances()
                .Select(i => new DesktopToolset { Name = i.Name, Version = i.Version, Root = i.VisualStudioRootPath,
                    Executable = Path.Combine(i.MSBuildPath, "amd64", "MSBuild.exe") });
#else
            var candidates = DiscoverDesktopInstances();
#endif
            var root = requested == null ? null : Path.GetFullPath(requested).TrimEnd('\\', '/');
            return candidates.Where(i => i.Version >= new Version(17, 14) && File.Exists(i.Executable))
                .Where(i => root == null || StringComparer.OrdinalIgnoreCase.Equals(i.Root.TrimEnd('\\', '/'), root))
                .OrderByDescending(i => i.Version.Major == 17).ThenByDescending(i => i.Version).FirstOrDefault();
        }

#if !NETFRAMEWORK
        private static IEnumerable<DesktopToolset> DiscoverDesktopInstances()
        {
            var installer = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var vswhere = Path.Combine(installer, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere)) return Array.Empty<DesktopToolset>();
            using (var process = Process.Start(new ProcessStartInfo(vswhere, "-products * -requires Microsoft.Component.MSBuild -format json -utf8")
            {
                UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                CreateNoWindow = true
            }))
            {
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0) throw new InvalidOperationException($"Visual Studio discovery exited {process.ExitCode}.");
                return JArray.Parse(output).Select(item =>
                {
                    var root = (string)item["installationPath"];
                    return new DesktopToolset { Name = (string)item["displayName"], Root = root,
                        Version = Version.Parse((string)item["installationVersion"]),
                        Executable = Path.Combine(root, "MSBuild", "Current", "Bin", "amd64", "MSBuild.exe") };
                }).ToArray();
            }
        }
#endif

        // The JIT must enter this method only after Locator has registered the toolset.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Probe(string[] paths)
        {
            using (var collection = new ProjectCollection())
            {
                foreach (var path in paths)
                {
                    try
                    {
                        var project = collection.LoadProject(path);
                        var frameworks = project.GetPropertyValue("TargetFrameworks");
                        if (frameworks.Length > 0 && project.GetPropertyValue("TargetFramework").Length == 0)
                        {
                            foreach (var framework in frameworks.Split(';'))
                            {
                                var properties = new System.Collections.Generic.Dictionary<string, string>
                                {
                                    ["TargetFramework"] = framework
                                };
                                Report(collection.LoadProject(path, properties, null));
                            }
                        }
                        else Report(project);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException($"Cannot evaluate {path}. Check the web build targets and SDK resolver. {ex.Message}", ex);
                    }
                }
            }
        }

        private static void Report(Project project)
        {
            Console.WriteLine("Project " + project.FullPath + " " + project.GetPropertyValue("TargetFramework"));
            Console.WriteLine("SDK " + project.GetPropertyValue("NETCoreSdkVersion"));
            foreach (var import in project.Imports)
                Console.WriteLine("Import " + import.ImportedProject.FullPath);
            foreach (var item in project.GetItems("Compile"))
                Console.WriteLine($"Compile {item.EvaluatedInclude} from {item.Xml.ContainingProject.FullPath}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string[] FindTargets(string solution, string root, IEnumerable<string> targets) =>
            FindTargetsInSolution(SolutionFile.Parse(solution), root, targets);

        internal static string[] FindTargetsInSolution(SolutionFile solution, string root, IEnumerable<string> targets)
        {
            var projects = solution.ProjectsInOrder
                .Where(p => p.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Select(p => new { Id = ProjectPaths.Id(root, p.AbsolutePath), p.ProjectName, p.AbsolutePath }).ToList();
            var collision = projects.GroupBy(p => p.Id).FirstOrDefault(g => g.Count() > 1);
            if (collision != null)
                throw new InvalidDataException($"Multiple solution entries have project ID '{collision.Key}': "
                    + string.Join(", ", collision.Select(p => p.AbsolutePath)));
            string Resolve(string target)
            {
                var id = ProjectPaths.Id(root, target);
                var match = projects.FirstOrDefault(p => p.Id == id);
                if (match != null) return match.Id;
                var matches = projects.Where(p => StringComparer.OrdinalIgnoreCase.Equals(target, p.ProjectName)
                    || StringComparer.OrdinalIgnoreCase.Equals(target, Path.GetFileNameWithoutExtension(p.Id)))
                    .Select(p => p.Id).OrderBy(p => p, StringComparer.Ordinal).ToList();
                if (matches.Count == 1) return matches[0];
                throw new InvalidDataException(matches.Count == 0 ? $"Unknown solution target '{target}'. Supply its repository-relative path."
                    : $"Ambiguous target '{target}'. Use one of: {string.Join(", ", matches)}");
            }
            return targets.Select(Resolve).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }

        internal static string TargetName(SolutionFile solution, ProjectInSolution project, string target)
        {
            var names = new Stack<string>();
            for (var entry = project; entry != null;)
            {
                names.Push(entry.ProjectName);
                entry = entry.ParentProjectGuid == null ? null : solution.ProjectsByGuid[entry.ParentProjectGuid];
            }
            var name = Regex.Replace(string.Join("\\", names), "[%$@;.()']", "_");
            if (new[] { "Build", "Rebuild", "Clean", "Publish" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                name = "Solution:" + name;
            return name + ":" + target;
        }
    }

    internal sealed class DesktopToolset
    {
        public string Name, Root, Executable;
        public Version Version;

        public static DesktopToolset FromPath(string executable)
        {
            var file = Path.GetFullPath(executable);
            if (!File.Exists(file) || !Path.GetFileName(file).Equals("MSBuild.exe", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("Specify an existing Visual Studio MSBuild.exe with --msbuild.", file);
            var directory = new DirectoryInfo(Path.GetDirectoryName(file));
            while (directory != null && !directory.Name.Equals("MSBuild", StringComparison.OrdinalIgnoreCase))
                directory = directory.Parent;
            var version = FileVersionInfo.GetVersionInfo(file);
            return new DesktopToolset { Name = "Visual Studio MSBuild", Root = directory?.Parent?.FullName, Executable = file,
                Version = new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart, version.FilePrivatePart) };
        }
    }
}
