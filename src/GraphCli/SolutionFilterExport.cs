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

            public Source(string root, string entry)
            {
                Root = root;
                Entry = entry;
            }
        }

        public static Source ForValidation(JObject snapshot, string graphFile)
        {
            var scope = snapshot["scope"];
            var mode = (string)scope["mode"];
            if (mode != "solution" && mode != "solutionTarget")
            {
                Console.Error.WriteLine("Solution filters require a solution input. Skipping .slnf export.");
                return null;
            }
            var entryPoint = (string)scope["entryPoint"];
            if (string.IsNullOrWhiteSpace(entryPoint) || !entryPoint.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                Path.IsPathRooted(entryPoint) || entryPoint.StartsWith("external:", StringComparison.Ordinal))
                throw new InvalidDataException("The graph has no repository-relative solution entry point.");

            var metadataPath = Path.Combine(Path.GetDirectoryName(graphFile), "run-metadata.json");
            if (File.Exists(metadataPath))
            {
                var metadata = JObject.Parse(File.ReadAllText(metadataPath));
                var root = PlanGraph.Value(metadata["inputRoot"]) ?? PlanGraph.Value(metadata["manifest"]?["repositoryRoot"]);
                if (root != null && Path.IsPathRooted(root))
                {
                    var entry = Path.GetFullPath(Path.Combine(root, entryPoint));
                    if (File.Exists(entry)) return new Source(root, entry);
                }
            }

            foreach (var directory in new[] { Path.GetDirectoryName(graphFile), Directory.GetCurrentDirectory() })
                for (var root = new DirectoryInfo(directory); root != null; root = root.Parent)
                {
                    var entry = Path.GetFullPath(Path.Combine(root.FullName, entryPoint));
                    if (File.Exists(entry)) return new Source(root.FullName, entry);
                }
            throw new FileNotFoundException($"Cannot locate the graph's solution '{entryPoint}'. Keep run-metadata.json beside graph.json or run from the input checkout.");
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
            var inventory = new HashSet<string>(graph.Graph.Nodes, StringComparer.Ordinal);
            // A binary-output constraint orders the schedule without necessarily invoking a build.
            var buildInvocations = new DirectedGraph(inventory, ((JArray)snapshot["edges"]).OfType<JObject>()
                .Where(edge => IsBuildInvocation(PlanGraph.Value(edge["kind"])))
                .Select(edge => (From: PlanGraph.Value(edge["prerequisite"]), To: PlanGraph.Value(edge["consumer"])))
                .Where(edge => inventory.Contains(edge.From) && inventory.Contains(edge.To)));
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
                var stem = Regex.Replace(id, "[^a-zA-Z0-9_.-]", "_").Trim('.');
                if (stem.Length > 80) stem = stem.Substring(0, 80).TrimEnd('.');
                if (stem.Length == 0 || Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase))
                    stem = "batch-" + stem;
                var candidate = stem + ".slnf";
                for (var counter = 2; !available.Add(candidate); counter++)
                    candidate = stem + "-" + counter.ToString(CultureInfo.InvariantCulture) + ".slnf";
                result.Add(id, candidate);
            }
            return result;
        }
    }
}
