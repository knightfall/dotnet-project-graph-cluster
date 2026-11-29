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

namespace GraphCli
{
    internal static class Toolset
    {
        private static string banner;

        public static string Register()
        {
            if (banner != null) return banner;
            if (!Environment.Is64BitProcess)
                throw new InvalidOperationException("Run the x64 CLI for full-framework MSBuild.");

            var instance = FindVisualStudio();
            var exe = VisualStudioExecutable(instance);
            var bin = Path.GetDirectoryName(exe);
            var nuget = Path.Combine(instance.VisualStudioRootPath, @"Common7\IDE\CommonExtensions\Microsoft\NuGet");
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", exe);
            Environment.SetEnvironmentVariable("VisualStudioVersion", instance.Version.Major + ".0");
            MSBuildLocator.RegisterMSBuildPath(Directory.Exists(nuget) ? new[] { bin, nuget } : new[] { bin });
            return banner = $"{instance.Name} {instance.Version}, MSBuild {FileVersionInfo.GetVersionInfo(exe).FileVersion}, x64, {exe}";
        }

        public static VisualStudioInstance FindVisualStudio()
        {
            var requested = Environment.GetEnvironmentVariable("GRAPH_VS_INSTANCE");
            var candidates = MSBuildLocator.QueryVisualStudioInstances()
                .Where(i => i.Version >= new Version(17, 14))
                .Where(i => requested == null || StringComparer.OrdinalIgnoreCase.Equals(
                    i.VisualStudioRootPath.TrimEnd('\\'), Path.GetFullPath(requested).TrimEnd('\\')))
                .OrderByDescending(i => i.Version.Major == 17)
                .ThenByDescending(i => i.Version);
            var instance = candidates.FirstOrDefault();
            if (instance == null)
                throw new InvalidOperationException("Install VS 2022 17.14+ or compatible Build Tools with the web build workload. Check GRAPH_VS_INSTANCE.");
            return instance;
        }

        public static string VisualStudioExecutable(VisualStudioInstance instance)
        {
            var exe = Path.Combine(instance.MSBuildPath, "amd64", "MSBuild.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Missing x64 MSBuild executable", exe);
            return exe;
        }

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
            FindTargets(SolutionFile.Parse(solution), root, targets);

        internal static string[] FindTargets(SolutionFile solution, string root, IEnumerable<string> targets)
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
}
