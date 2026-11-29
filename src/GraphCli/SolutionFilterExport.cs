using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal static class SolutionFilterExport
    {
        internal sealed class Source
        {
            public readonly string Root, Entry;
            public readonly JArray CaptureSelections;

            public Source(string root, string entry, JArray captureSelections = null)
            {
                Root = root;
                Entry = entry;
                CaptureSelections = captureSelections ?? new JArray();
            }
        }

        public static Source ForValidation(JObject snapshot, string graphFile, bool allowProject = false)
        {
            var scope = snapshot["scope"];
            var mode = (string)scope["mode"];
            var project = mode == "project";
            if (mode != "solution" && mode != "solutionTarget" && !(allowProject && project))
            {
                Console.Error.WriteLine("Solution filters require a solution input. Skipping .slnf export.");
                return null;
            }
            var entryPoint = (string)scope["entryPoint"];
            var extension = project ? ".csproj" : ".sln";
            if (string.IsNullOrWhiteSpace(entryPoint) || !entryPoint.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
                Path.IsPathRooted(entryPoint) || entryPoint.StartsWith("external:", StringComparison.Ordinal))
                throw new InvalidDataException($"The graph has no repository-relative {extension} entry point.");
            string FindEntry(string root)
            {
                var resolved = FindSourcePath(root, entryPoint);
                if (resolved == null || allowProject) return resolved;
                // Preserve the filter path spelling used in existing report outputs.
                var normalized = Path.GetFullPath(Path.Combine(root, entryPoint));
                return File.Exists(normalized) ? normalized : resolved;
            }

            var metadataPath = Path.Combine(Path.GetDirectoryName(graphFile), "run-metadata.json");
            JArray captureSelections = null;
            if (File.Exists(metadataPath))
            {
                var metadata = JObject.Parse(File.ReadAllText(metadataPath));
                captureSelections = metadata["manifest"]?["captures"] as JArray ?? metadata["captureSelections"] as JArray;
                var root = PlanGraph.Value(metadata["inputRoot"]);
                if (!IsLocalAbsolutePath(root)) root = PlanGraph.Value(metadata["manifest"]?["repositoryRoot"]);
                if (IsLocalAbsolutePath(root))
                {
                    var originalEntry = PlanGraph.Value(metadata["inputEntry"]);
                    if (IsLocalAbsolutePath(originalEntry) && File.Exists(originalEntry) &&
                        ProjectPaths.Id(root, originalEntry) == entryPoint)
                        return new Source(root, originalEntry, captureSelections);
                    var entry = FindEntry(root);
                    if (entry != null) return new Source(root, entry, captureSelections);
                }
            }

            foreach (var directory in new[] { Path.GetDirectoryName(graphFile), Directory.GetCurrentDirectory() })
                for (var root = new DirectoryInfo(directory); root != null; root = root.Parent)
                {
                    var entry = FindEntry(root.FullName);
                    if (entry != null) return new Source(root.FullName, entry, captureSelections);
                }
            throw new FileNotFoundException($"Cannot locate the graph input '{entryPoint}'. Keep run-metadata.json beside graph.json or run from the input checkout.");
        }

        private static bool IsLocalAbsolutePath(string path) => !string.IsNullOrWhiteSpace(path) &&
            !path.Replace('\\', '/').StartsWith("//", StringComparison.Ordinal) &&
            path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathRooted(path) &&
            Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc;

        internal static string FindSourcePath(string root, string id)
        {
            // Graph IDs preserve identity independent of casing. Recover the actual spelling
            // so an emitted solution can also be moved to a case-sensitive filesystem.
            var path = root;
            foreach (var part in id.Split('/'))
            {
                if (part.Length == 0 || part == "." || part == ".." ||
                    part.IndexOfAny(new[] { '\\', ':', '*', '?' }) >= 0 || !Directory.Exists(path)) return null;
                var matches = Directory.EnumerateFileSystemEntries(path)
                    .Where(candidate => StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(candidate), part)).Take(2).ToArray();
                if (matches.Length != 1) return null;
                path = matches[0];
            }
            return File.Exists(path) ? path : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, string> Write(string staging, string destination, Source source,
            JObject snapshot, PlanGraph graph, IReadOnlyDictionary<string, JToken> batches)
        {
            var folder = Path.Combine(staging, "slnf");
            Directory.CreateDirectory(folder);
            var solutionPath = RelativePath(Path.Combine(destination, "slnf"), source.Entry);
            var solutionProjects = SolutionFile.Parse(source.Entry).ProjectsInOrder
                .Where(p => p.ProjectType != SolutionProjectType.SolutionFolder)
                .ToDictionary(p => ProjectPaths.Id(source.Root, p.AbsolutePath), p => p.RelativePath.Replace('/', '\\'), StringComparer.Ordinal);
            var buildInvocations = BuildInvocations(snapshot, graph);
            var names = Filenames(batches.Keys);
            var rows = new List<string[]>();
            foreach (var id in names.Keys.OrderBy(id => id, StringComparer.Ordinal))
            {
                var members = batches[id]["members"].Values<string>().ToArray();
                var included = graph.Graph.Walk(members, reverse: true).Keys.Where(solutionProjects.ContainsKey).ToArray();
                var projects = included.Select(project => solutionProjects[project])
                    .OrderBy(path => path, StringComparer.Ordinal).ToArray();
                var covered = buildInvocations.Walk(included, reverse: true);
                var uncovered = members.Where(project => !covered.ContainsKey(project)).ToArray();
                if (projects.Length == 0)
                    Console.Error.WriteLine($"Batch '{id}' has no projects in the solution. Its filter has no build roots.");
                if (uncovered.Length > 0)
                    Console.Error.WriteLine($"Batch '{id}' requires direct project builds for: {string.Join(", ", uncovered)}.");
                var filter = new JObject { ["solution"] = new JObject { ["path"] = solutionPath, ["projects"] = new JArray(projects) } };
                ReportExport.Save(folder, names[id], filter.ToString() + "\n");
                rows.Add(new[] { id, names[id], members.Length.ToString(CultureInfo.InvariantCulture),
                    projects.Length.ToString(CultureInfo.InvariantCulture), string.Join(", ", uncovered) });
            }
            ReportExport.Csv(folder, "index.csv",
                new[] { "BatchId", "SolutionFilter", "BatchMemberCount", "ClosureProjectCount", "MembersRequiringDirectBuild" }, rows);
            return names;
        }

        private static bool IsBuildInvocation(string kind) =>
            kind == "projectBuild" || kind == "solutionBuild" || kind == "transitiveBuild" || kind == "customBuild";

        internal static DirectedGraph BuildInvocations(JObject snapshot, PlanGraph graph)
        {
            var inventory = new HashSet<string>(graph.Graph.Nodes, StringComparer.Ordinal);
            // Binary output constraints order the schedule without necessarily invoking a build.
            return new DirectedGraph(inventory, ((JArray)snapshot["edges"]).OfType<JObject>()
                .Where(edge => IsBuildInvocation(PlanGraph.Value(edge["kind"])))
                .Select(edge => (From: PlanGraph.Value(edge["prerequisite"]), To: PlanGraph.Value(edge["consumer"])))
                .Where(edge => inventory.Contains(edge.From) && inventory.Contains(edge.To)));
        }

        internal static string RelativePath(string directory, string file)
        {
            var from = new Uri(Path.GetFullPath(directory).TrimEnd('\\', '/') + "\\");
            var to = new Uri(Path.GetFullPath(file));
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetPathRoot(from.LocalPath), Path.GetPathRoot(to.LocalPath)))
                return to.LocalPath;
            return Uri.UnescapeDataString(from.MakeRelativeUri(to).ToString()).Replace('/', '\\');
        }

        internal static Dictionary<string, string> Filenames(IEnumerable<string> ids)
        {
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in ids.OrderBy(id => id, StringComparer.Ordinal))
            {
                result.Add(id, UniqueFilename(id, ".slnf", available));
            }
            return result;
        }

        internal static string UniqueFilename(string name, string extension, HashSet<string> available)
        {
            var stem = Regex.Replace(name, "[^a-zA-Z0-9_.-]", "_").Trim('.');
            if (stem.Length > 80) stem = stem.Substring(0, 80).TrimEnd('.');
            if (stem.Length == 0 || Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase))
                stem = "batch-" + stem;
            var candidate = stem + extension;
            for (var counter = 2; !available.Add(candidate); counter++)
                candidate = stem + "-" + counter.ToString(CultureInfo.InvariantCulture) + extension;
            return candidate;
        }
    }
}
