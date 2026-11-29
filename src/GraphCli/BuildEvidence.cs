using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace GraphCli
{
    internal sealed class EvidenceReport
    {
        public List<Coverage> Coverage = new List<Coverage>();
        public List<Observation> Observations = new List<Observation>();
        public List<CaptureResult> Captures = new List<CaptureResult>();

        public string ToJson() => JsonConvert.SerializeObject(this, Formatting.Indented,
            new JsonSerializerSettings { ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() } });
    }

    internal sealed class Coverage
    {
        public string Project, Selection, Evaluation, Status, Detail;
        public bool SolutionExcluded;
    }

    internal sealed class Observation
    {
        public string Prerequisite, Consumer, Selection, Kind, Locator, Path, Parameter, OriginalItem, ResolvedFrom, SourceTarget;
        public string ProducerEvaluation, ConsumerEvaluation;
        public bool RequiresBuild, BinaryCompatibility, BuildInvokesProducer;
        public List<string> Candidates;
        public List<string> CopyHops;
    }

    internal sealed class CaptureResult
    {
        public string Selection, Status, Detail;
        public long Bytes;
        public double ParseSeconds;
        internal readonly HashSet<string> ErrorProjects = new HashSet<string>(StringComparer.Ordinal);
    }

    internal sealed class BuildEvidence
    {
        private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
        private readonly CaptureInput input;
        private readonly InventoryData inventory;
        private readonly EvidenceReport report = new EvidenceReport();

        private BuildEvidence(CaptureInput input, InventoryData inventory)
        {
            this.input = input;
            this.inventory = inventory;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static EvidenceReport Read(CaptureInput input, InventoryData inventory)
        {
            var reader = new BuildEvidence(input, inventory);
            var sourceError = SourceMismatch(input.Root, input.Entry, input.SourceRevision);
            foreach (var selection in input.Selections) reader.Reconcile(selection, sourceError);
            return reader.report;
        }

        private void Reconcile(CaptureSelection selection, string sourceError)
        {
            BuildCapture build = null;
            var result = new CaptureResult { Selection = selection.Id };
            report.Captures.Add(result);
            try
            {
                if (sourceError != null) throw new InvalidDataException(sourceError);
                if (string.IsNullOrWhiteSpace(selection.LogPath))
                    throw new FileNotFoundException("Manifest capture has no logPath.");
                var log = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(input.File), selection.LogPath));
                var timer = Stopwatch.StartNew();
                build = BuildCapture.Read(log, selection.Sha256);
                result.ParseSeconds = timer.Elapsed.TotalSeconds;
                result.Bytes = build.Bytes;
                CheckCapture(selection, build);
                result.Status = build.Succeeded == true ? "matched" : "failed";
                if (build.Succeeded != true)
                {
                    result.Detail = "Capture did not record a successful overall build.";
                    var byPath = inventory.Projects.ToDictionary(p => p.Path, PathComparer);
                    foreach (var path in build.ErrorProjects)
                        result.ErrorProjects.Add(path != null && byPath.TryGetValue(input.Remap(path), out var project) ? project.Id : null);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is FormatException)
            {
                result.Status = "unavailable";
                result.Detail = ex.Message;
                build = null;
            }

            var compilations = new HashSet<BuildExecution>();
            if (build != null)
            {
                foreach (var execution in build.Projects.Where(p => p.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                {
                    execution.Id = ProjectPaths.Id(input.Root, input.Remap(execution.Path));
                    if (inventory.ById.TryGetValue(execution.Id, out var project))
                        execution.Evaluation = Match(project, selection, execution);
                }
                foreach (var task in build.Tasks.Where(t => t.Name == "Csc" && t.Succeeded))
                    compilations.Add(task.Project);
                ReadInvocations(selection, build);
                ReadReferences(selection, build);
            }
            ReadCoverage(selection, build, result, compilations);
            foreach (var project in inventory.Projects)
            foreach (var evaluation in project.Evaluations.Where(e => e.Selection == selection.Id))
            foreach (var declaration in evaluation.References.Where(r => r.Project != null))
            {
                report.Observations.Add(new Observation
                {
                    Consumer = project.Id, Prerequisite = declaration.Project, Selection = selection.Id,
                    ConsumerEvaluation = evaluation.Id,
                    ProducerEvaluation = declaration.ReferencedEvaluations.Count == 1 ? declaration.ReferencedEvaluations[0] : null,
                    Kind = "projectDeclaration", Locator = declaration.Source + "#ProjectReference/" + declaration.Include
                });
            }
            foreach (var requirement in inventory.SolutionDependencies.Where(d => d.Selection == selection.Id))
            {
                report.Observations.Add(new Observation
                {
                    Consumer = requirement.Consumer, Prerequisite = requirement.Prerequisite, Selection = selection.Id,
                    Kind = "solutionDeclaration", Locator = requirement.Source, RequiresBuild = requirement.Applicable
                });
            }
        }

        internal static string SourceMismatch(string root, string entry, string revision, bool entireCheckout = false)
        {
            if (!Regex.IsMatch(revision ?? "", "^[a-fA-F0-9]{40}$")) return null;
            var git = CaptureRunner.FindExecutable("git");
            if (git == null) return $"Cannot verify capture revision {revision}: Git was not found on PATH.";
            // Captures can survive revisions that change the tool outside the input tree.
            // Include root MSBuild settings because an import can affect any project below.
            var relative = CaptureRunner.RelativeEntry(root, entry);
            var slash = relative.IndexOf('/');
            var scope = entireCheckout || slash < 0 ? "." : relative.Substring(0, slash);
            var start = new ProcessStartInfo(git,
                $"--no-optional-locks --literal-pathspecs diff --name-only {revision} -- {CaptureRunner.Quote(scope)} Directory.Build.props Directory.Build.targets Directory.Packages.props global.json")
            {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true
            };
            try
            {
                using (var process = Process.Start(start))
                {
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    process.WaitForExit();
                    if (process.ExitCode != 0) return $"Cannot verify capture revision {revision}: {stderr.Result.Trim()}";
                    if (!string.IsNullOrWhiteSpace(stdout.Result)) return $"Input files differ from capture revision {revision}: {stdout.Result.Trim()}";
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return $"Cannot verify capture revision {revision}: {ex.Message}";
            }
            return null;
        }

        private void CheckCapture(CaptureSelection selection, BuildCapture build)
        {
            var rootProject = build.Projects.FirstOrDefault();
            if (rootProject == null || !PathComparer.Equals(input.Remap(rootProject.Path), input.Entry))
                throw new InvalidDataException($"Binlog entry '{rootProject?.Path}' differs from manifest input '{input.Entry}'.");
            foreach (var pair in selection.GlobalProperties)
            {
                var recorded = rootProject.Properties.TryGetValue(pair.Key, out var observed);
                var implicitSelection = (pair.Key == "Configuration" || pair.Key == "Platform") &&
                    selection.ImplicitSelectionProperties?.Contains(pair.Key, PathComparer) == true;
                if (!recorded && implicitSelection && !rootProject.SelectionProperties.TryGetValue(pair.Key, out observed))
                    continue;
                if ((!recorded && !implicitSelection) || !PropertyMatches(pair.Key, pair.Value, input.Remap(observed)))
                    throw new InvalidDataException($"Binlog {pair.Key} '{observed}' differs from manifest value '{pair.Value}'.");
            }
            if (selection.Targets?.Length > 0 && !TargetsMatch(selection.Targets, rootProject.Targets))
                throw new InvalidDataException($"Binlog targets '{rootProject.Targets}' differ from manifest '{string.Join(";", selection.Targets)}'.");
            var toolchain = selection.Toolchain ?? input.Document["toolchain"];
            var expectedVersion = (string)toolchain?["version"];
            var expectedExecutable = (string)toolchain?["msbuildPath"];
            if (expectedExecutable != null && build.Executable != null && !PathComparer.Equals(expectedExecutable, build.Executable))
                throw new InvalidDataException($"Binlog MSBuild executable '{build.Executable}' differs from manifest '{expectedExecutable}'.");
            if (expectedVersion != null && build.Version != null)
            {
                string Prefix(string version) => string.Join(".", version.Split('.').Take(3));
                if (!PathComparer.Equals(Prefix(expectedVersion), Prefix(build.Version)))
                    throw new InvalidDataException($"Binlog MSBuild {build.Version} differs from manifest {expectedVersion}.");
            }
        }

        private bool TargetsMatch(IEnumerable<string> requested, string observed)
        {
            IEnumerable<string> Tokens(IEnumerable<string> values) =>
                values.Where(v => v != null).SelectMany(v => v.Split(';')).Select(t => t.Trim()).Where(t => t.Length > 0);

            var manifest = new HashSet<string>(Tokens(requested), PathComparer);
            var actual = Tokens(new[] { observed }).ToArray();
            if (manifest.SetEquals(actual)) return true;
            if (inventory.Mode != "solution") return false;

            // Match a qualified solution target to an unambiguous short or display name.
            // Exact spellings above also support custom targets and MSBuild's collision suffixes.
            string Clean(string name) => Regex.Replace(name, "[%$@;.()']", "_");
            var names = inventory.Projects.Where(p => p.SolutionMember).SelectMany(p =>
            {
                var qualified = string.IsNullOrEmpty(p.SolutionFolder) ? p.Name : p.SolutionFolder.Replace('/', '\\') + "\\" + p.Name;
                return new[] { p.Name, Clean(p.Name), qualified, Clean(qualified) }
                    .Select(name => (Name: name, Project: p.Id));
            }).ToLookup(entry => entry.Name, PathComparer);

            string Resolve(string target)
            {
                var separator = target.LastIndexOf(':');
                if (separator < 1) return target;
                var name = target.Substring(0, separator).Replace('/', '\\');
                var projects = names[name].Select(entry => entry.Project).Distinct(StringComparer.Ordinal).ToList();
                return projects.Count == 1 ? projects[0] + target.Substring(separator) : target;
            }
            return new HashSet<string>(manifest.Select(Resolve), PathComparer).SetEquals(actual.Select(Resolve));
        }

        private Evaluation Match(InventoryProject project, CaptureSelection selection, BuildExecution execution)
        {
            bool Matches(KeyValuePair<string, string> property)
            {
                if (execution.Properties.TryGetValue(property.Key, out var value))
                    return PropertyMatches(property.Key, property.Value, input.Remap(value));
                if (selection.ImplicitSelectionProperties?.Contains(property.Key, PathComparer) != true) return false;
                if (execution.SelectionProperties.TryGetValue(property.Key, out value))
                    return PropertyMatches(property.Key, property.Value, value);
                var fallback = PathComparer.Equals(property.Key, "Configuration") ? selection.Configuration : selection.Platform;
                return PropertyMatches(property.Key, property.Value, fallback);
            }
            var matches = project.Evaluations.Where(e => e.Selection == selection.Id && e.Error == null &&
                e.GlobalProperties.Where(p => !p.Key.StartsWith("Solution", StringComparison.OrdinalIgnoreCase) &&
                    !PathComparer.Equals(p.Key, "CurrentSolutionConfigurationContents") &&
                    !PathComparer.Equals(p.Key, "BuildingSolutionFile"))
                .All(Matches)).ToList();
            var exact = matches.Where(e => !execution.Properties.TryGetValue("TargetFramework", out var framework) ||
                !string.IsNullOrEmpty(framework) && PathComparer.Equals(framework, e.Framework)).ToList();
            // An explicit framework invocation can also match a project's default framework.
            // Prefer the evaluation with the actual global property when it exists.
            var explicitFramework = exact.Where(e => e.GlobalProperties.ContainsKey("TargetFramework")).ToList();
            if (explicitFramework.Count > 0) exact = explicitFramework;
            if (exact.Count == 1) return exact[0];
            var outer = exact.Where(e => e.Outer).ToList();
            return outer.Count == 1 ? outer[0] : null;
        }

        private static bool PropertyMatches(string key, string expected, string observed)
        {
            if (PathComparer.Equals(key, "Platform")) return PathComparer.Equals(expected.Replace(" ", ""), observed.Replace(" ", ""));
            return PathComparer.Equals(key, "Configuration") || PathComparer.Equals(key, "TargetFramework")
                ? PathComparer.Equals(expected, observed) : string.Equals(expected, observed, StringComparison.Ordinal);
        }

        private void ReadCoverage(CaptureSelection selection, BuildCapture build, CaptureResult result, HashSet<BuildExecution> compilations)
        {
            var byPath = (build?.Projects ?? new List<BuildExecution>()).Where(p => p.Id != null).ToLookup(p => p.Id, StringComparer.Ordinal);
            foreach (var project in inventory.Projects)
            {
                project.Mappings.TryGetValue(selection.Id, out var mapping);
                var excluded = project.SolutionMember && mapping?.Selected != true;
                var required = project.Evaluations.Where(e => e.Selection == selection.Id && !e.Outer).ToList();
                if (required.Count == 0 && !excluded && mapping?.Selected != true && byPath[project.Id].Count() == 0) continue;
                foreach (var evaluation in required.DefaultIfEmpty())
                {
                    var executions = byPath[project.Id].Where(p => p.Evaluation == evaluation).ToList();
                    var observed = executions.Any(p => p.Succeeded == true && compilations.Contains(p));
                    var failed = executions.Any(p => p.Succeeded == false) || evaluation?.Error != null;
                    var status = failed ? "failed" : observed ? "observed" :
                        excluded && evaluation == null && executions.Count == 0 ? "intentionallyExcluded" : "expectedMissing";
                    var detail = evaluation?.Error ?? result.Detail;
                    if (status == "expectedMissing" && detail == null)
                        detail = executions.Count == 0 ? "No matching project execution." : "No successful compilation in this capture.";
                    report.Coverage.Add(new Coverage
                    {
                        Project = project.Id, Selection = selection.Id, Evaluation = evaluation?.Id,
                        Status = status, SolutionExcluded = excluded, Detail = detail
                    });
                }
            }
        }

        private void ReadInvocations(CaptureSelection selection, BuildCapture build)
        {
            var tasks = build.Tasks.ToDictionary(t => t.Key, StringComparer.Ordinal);
            var declaredBySolution = new HashSet<string>(inventory.SolutionDependencies.Where(d => d.Selection == selection.Id && d.Applicable)
                .Select(d => d.Prerequisite + "\n" + d.Consumer), StringComparer.Ordinal);
            foreach (var execution in build.Projects.Where(p => p.Id != null && p.Parent != null && p.Succeeded == true))
            {
                if (!tasks.TryGetValue(execution.Parent, out var caller) || caller.Name != "MSBuild" || !caller.Succeeded ||
                    caller.Project.Id == null || execution.Id == caller.Project.Id || !BuildTarget(execution.Targets)) continue;
                var declaration = caller.Project.Evaluation?.References.FirstOrDefault(r => r.Project == execution.Id);
                var kind = declaration != null ? "projectBuild" :
                    declaredBySolution.Contains(execution.Id + "\n" + caller.Project.Id) ? "solutionBuild" :
                    caller.Target == "ResolveProjectReferences" ? "transitiveBuild" : "customBuild";
                report.Observations.Add(new Observation
                {
                    Prerequisite = execution.Id, Consumer = caller.Project.Id, Selection = selection.Id,
                    ConsumerEvaluation = caller.Project.Evaluation?.Id, ProducerEvaluation = execution.Evaluation?.Id,
                    Kind = kind,
                    Locator = $"{caller.Key} {caller.Target}/MSBuild → {execution.Key} {execution.Targets}",
                    Path = declaration?.Source, RequiresBuild = kind != "transitiveBuild"
                });
            }
        }

        private static bool BuildTarget(string targets) =>
            targets.Length == 0 || targets.Split(';').Any(t => PathComparer.Equals(t, "Build") || PathComparer.Equals(t, "Rebuild"));

        private void ReadReferences(CaptureSelection selection, BuildCapture build)
        {
            var files = new OutputProvenance(input, build);
            var invoked = new HashSet<string>(report.Observations
                .Where(o => o.Selection == selection.Id && o.RequiresBuild)
                .Select(o => o.Prerequisite + "\n" + o.Consumer), StringComparer.Ordinal);
            var evaluated = inventory.Projects
                .SelectMany(p => p.Evaluations.Where(e => e.Selection == selection.Id && !e.Outer &&
                    !string.IsNullOrEmpty(e.AssemblyName)).Select(e => new { Project = p.Id, Evaluation = e }))
                .ToLookup(x => x.Evaluation.AssemblyName, PathComparer);
            foreach (var task in build.Tasks.Where(t => t.Name == "ResolveAssemblyReference" && t.Succeeded && t.Project.Id != null))
            {
                foreach (var item in task.Parameters.Where(p => p.Output))
                {
                    var parameter = ReferenceParameter(item);
                    if (parameter == null || string.IsNullOrWhiteSpace(item.Value)) continue;
                    var path = files.Full(task.Project, item.Value);
                    var match = files.Match(path, task.Start, task.End);
                    var packageOrFramework = ClassifyExternal(path, item.ResolvedFrom) ??
                        (match.SourcePath == null ? null : ClassifyExternal(match.SourcePath, null));
                    var candidates = evaluated[Path.GetFileNameWithoutExtension(path)].Where(p => p.Project != task.Project.Id)
                        .Select(p => p.Project).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
                    var primary = parameter == "ResolvedFiles";
                    var producer = primary && match.Owner?.Evaluation != null && match.Owner.Succeeded == true &&
                        match.Owner.Id != task.Project.Id ? match.Owner : null;
                    var kind = producer != null ? (PathComparer.Equals(producer.Evaluation.TargetPath, files.Label(path)) ?
                        "currentOutput" : "stagedOutput") : packageOrFramework ??
                        (primary && candidates.Count > 0 ? "ambiguousOutput" : "externalAssembly");
                    report.Observations.Add(new Observation
                    {
                        Selection = selection.Id, Consumer = task.Project.Id, Kind = kind,
                        ConsumerEvaluation = task.Project.Evaluation?.Id, ProducerEvaluation = producer?.Evaluation?.Id,
                        Prerequisite = producer?.Id, Parameter = parameter, OriginalItem = files.LabelMetadata(item.OriginalItem),
                        ResolvedFrom = files.LabelMetadata(item.ResolvedFrom), SourceTarget = item.SourceTarget,
                        Locator = $"{task.Key} {task.Target}/ResolveAssemblyReference/{parameter}",
                        Path = files.Label(path), Candidates = kind == "ambiguousOutput" ? candidates : null,
                        CopyHops = match.Hops.Count > 0 ? match.Hops : null, BinaryCompatibility = producer != null,
                        BuildInvokesProducer = producer != null && invoked.Contains(producer.Id + "\n" + task.Project.Id)
                    });
                }
            }
        }

        private static string ReferenceParameter(BuildParameter item)
        {
            if (item.Name == "ResolvedFiles" || item.ItemType == "ReferencePath") return "ResolvedFiles";
            if (item.Name == "ResolvedDependencyFiles" || item.ItemType == "ReferenceDependencyPaths") return "ResolvedDependencyFiles";
            return null;
        }

        private static string ClassifyExternal(string path, string resolvedFrom)
        {
            path = path.Replace('\\', '/');
            if (PathComparer.Equals(resolvedFrom, "{GAC}")) return "gac";
            if (PathComparer.Equals(resolvedFrom, "{TargetFrameworkDirectory}") ||
                path.IndexOf("/Reference Assemblies/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.IndexOf("/microsoft.netframework.referenceassemblies.", StringComparison.OrdinalIgnoreCase) >= 0) return "targetingPack";
            if (path.IndexOf("/.nuget/packages/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                Regex.IsMatch(path, @"/packages/[^/]+\.\d[\w.\-+]*(?:/|$)", RegexOptions.IgnoreCase)) return "package";
            return null;
        }
    }
}
