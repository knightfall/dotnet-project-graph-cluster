using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;
using Newtonsoft.Json;

namespace GraphCli
{
    internal sealed class InventoryReader
    {
        private readonly CaptureInput input;
        private readonly InventoryData data = new InventoryData();
        private readonly SolutionFile solution;
        private readonly Dictionary<string, Evaluation> instances = new Dictionary<string, Evaluation>(StringComparer.Ordinal);

        private InventoryReader(CaptureInput input)
        {
            this.input = input;
            data.EntryPoint = ProjectPaths.Id(input.Root, input.Entry);
            if (input.Entry.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)) solution = SolutionFile.Parse(input.Entry);
            data.Mode = solution == null ? "project" : "solution";
            data.ConsumerVisibility = solution == null ? "Only consumers discovered from the project root are visible." : "Solution members and traversed prerequisites are visible.";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static InventoryData Read(CaptureInput input)
        {
            var reader = new InventoryReader(input);
            foreach (var selection in input.Selections) reader.ReadSelection(selection);
            foreach (var node in reader.data.Projects) node.Evaluations.Sort((a,b) => string.CompareOrdinal(a.Id,b.Id));
            return reader.data;
        }

        private void ReadSelection(CaptureSelection capture)
        {
            if (solution != null) ReadSolution(capture);
            using (var collection = new ProjectCollection())
            {
                ProjectGraph graph;
                try
                {
                    graph = new ProjectGraph(input.Entry, capture.GlobalProperties, collection);
                }
                catch (Exception ex) when (ex is InvalidProjectFileException || ex is AggregateException || ex is Microsoft.Build.Exceptions.CircularDependencyException || ex is ArgumentException || ex is InvalidOperationException)
                {
                    // A broken import or cycle in one branch must not hide the other projects.
                    data.Diagnostics.Add($"{capture.Id}: static graph unavailable: {ex.GetBaseException().Message}");
                    Recover(capture, collection);
                    return;
                }
                var evaluations = new Dictionary<ProjectGraphNode, Evaluation>();
                foreach (var node in graph.ProjectNodes)
                {
                    var project = data.Project(input.Root, node.ProjectInstance.FullPath);
                    var properties = new Dictionary<string,string>(node.ProjectInstance.GlobalProperties, StringComparer.OrdinalIgnoreCase);
                    if (!capture.GlobalProperties.ContainsKey("IsGraphBuild")) properties.Remove("IsGraphBuild");
                    try
                    {
                        var actual = new ProjectInstance(project.Path, properties, null, collection);
                        evaluations[node] = Describe(project, capture, actual);
                    }
                    catch (InvalidProjectFileException ex)
                    {
                        var evaluation = Instance(project, capture, properties);
                        evaluation.Error = $"Cannot evaluate {project.Id} in {capture.Id}: {ex.Message}";
                        evaluations[node] = evaluation;
                    }
                }
                foreach (var node in graph.ProjectNodes)
                {
                    foreach (var declaration in evaluations[node].References.Where(r => r.Kind == "ProjectReference"))
                    {
                        data.ById[declaration.Project].Traversed = true;
                        // Static graph can add solution, transitive, and inner-build edges.
                        // Only attach instances of the declared reference's own project here.
                        var candidates = node.ProjectReferences
                            .Where(n => ProjectPaths.Id(input.Root, n.ProjectInstance.FullPath) == declaration.Project)
                            .Select(n => evaluations[n]).Distinct().OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
                        if (candidates.Count > 0)
                            BindReference(evaluations[node], declaration, candidates);
                        else
                        {
                            var properties = new Dictionary<string,string>(evaluations[node].GlobalProperties, StringComparer.OrdinalIgnoreCase);
                            RecoverReference(capture, collection, node.ProjectInstance, properties, declaration);
                        }
                    }
                }
                foreach (var missing in data.Projects.Where(p => p.Mappings.TryGetValue(capture.Id, out var m) && m.Selected &&
                    !p.Evaluations.Any(e => e.Selection == capture.Id)).ToList())
                {
                    var ev = Instance(missing, capture, capture.GlobalProperties);
                    ev.Error = $"The selected project {missing.Id} was unavailable to MSBuild static graph evaluation.";
                }
            }
        }

        private static void BindReference(Evaluation consumer, Declaration reference, List<Evaluation> candidates)
        {
            foreach (var key in new[] { "AdditionalProperties", "Properties", "SetConfiguration", "SetPlatform", "SetTargetFramework" })
            {
                if (!reference.Metadata.TryGetValue(key, out var properties)) continue;
                foreach (var pair in properties.Split(';').Select(s => s.Split(new[] { '=' }, 2)).Where(p => p.Length == 2))
                    candidates = candidates.Where(c => c.GlobalProperties.TryGetValue(pair[0].Trim(), out var value) &&
                        StringComparer.OrdinalIgnoreCase.Equals(value, pair[1])).ToList();
            }
            var inner = candidates.Where(c => !c.Outer).ToList();
            if (inner.Count > 1)
            {
                var exact = inner.Where(c => c.FrameworkMoniker == consumer.FrameworkMoniker).ToList();
                if (exact.Count == 1) inner = exact;
            }
            if (inner.Count == 1) reference.ReferencedEvaluations.Add(inner[0].Id);
            else reference.CandidateEvaluations.AddRange(candidates.Select(c => c.Id));
        }

        private void ReadSolution(CaptureSelection capture)
        {
            var selected = capture.Configuration + "|" + capture.Platform;
            if (!solution.SolutionConfigurations.Any(c => string.Equals(c.FullName, selected, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Solution has no configuration '{selected}'.");
            var records = solution.ProjectsInOrder.Where(p => p.ProjectType != SolutionProjectType.SolutionFolder).ToList();
            foreach (var source in records)
            {
                var project = data.Project(input.Root, source.AbsolutePath);
                if (project.Mappings.ContainsKey(capture.Id))
                    throw new InvalidDataException($"Solution path collision for '{project.Id}'.");
                project.SolutionMember = true;
                project.Name = source.ProjectName;
                project.SolutionType = source.ProjectType.ToString();
                var folders = new Stack<string>();
                var parent = source.ParentProjectGuid;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (parent != null && seen.Add(parent) && solution.ProjectsByGuid.TryGetValue(parent, out var folder))
                {
                    folders.Push(folder.ProjectName);
                    parent = folder.ParentProjectGuid;
                }
                project.SolutionFolder = string.Join("/", folders);
                source.ProjectConfigurations.TryGetValue(selected, out var mapping);
                project.Mappings.Add(capture.Id, new SelectionMapping { Selected = mapping?.IncludeInBuild == true,
                    Configuration = mapping?.ConfigurationName, Platform = mapping?.PlatformName });
            }
            foreach (var source in records)
            {
                var consumer = data.Project(input.Root, source.AbsolutePath);
                foreach (var guid in source.Dependencies)
                {
                    if (!solution.ProjectsByGuid.TryGetValue(guid, out var prerequisite))
                        throw new InvalidDataException($"Solution dependency {guid} for {consumer.Id} is missing.");
                    var producer = data.Project(input.Root, prerequisite.AbsolutePath);
                    data.SolutionDependencies.Add(new SolutionRequirement { Consumer = consumer.Id, Prerequisite = producer.Id,
                        Source = data.EntryPoint + "#" + source.ProjectGuid + "/ProjectDependencies/" + guid, Selection = capture.Id,
                        Applicable = consumer.Mappings[capture.Id].Selected && producer.Mappings.TryGetValue(capture.Id, out var mapping) && mapping.Selected });
                }
            }
        }

        private Evaluation Describe(InventoryProject record, CaptureSelection capture, ProjectInstance project)
        {
            var ev = Instance(record, capture, project.GlobalProperties);
            ev.Configuration = project.GetPropertyValue("Configuration");
            ev.Platform = project.GetPropertyValue("Platform");
            ev.Framework = project.GetPropertyValue("TargetFramework");
            ev.FrameworkMoniker = project.GetPropertyValue("TargetFrameworkMoniker");
            if (ev.Framework.Length == 0) ev.Framework = project.GetPropertyValue("TargetFrameworkVersion");
            ev.Outer = string.Equals(project.GetPropertyValue("IsCrossTargetingBuild"), "true", StringComparison.OrdinalIgnoreCase);
            ev.AssemblyName = project.GetPropertyValue("AssemblyName");
            ev.OutputType = project.GetPropertyValue("OutputType");
            ev.TargetPath = Label(project.GetPropertyValue("TargetPath"));
            ev.Style = project.GetPropertyValue("UsingMicrosoftNETSdk").Equals("true", StringComparison.OrdinalIgnoreCase) ? "sdk" : "classic";
            if (!record.Id.EndsWith(".csproj", StringComparison.Ordinal))
            {
                ev.Error = "Unsupported project type: " + record.Id;
                return ev;
            }
            foreach (var kind in new[] { "ProjectReference", "Reference", "PackageReference", "COMReference", "NativeReference" })
            {
                foreach (var item in project.GetItems(kind))
                {
                    var declaration = new Declaration { Kind = kind, Include = item.EvaluatedInclude, Source = Label(item.GetMetadataValue("DefiningProjectFullPath")) };
                    foreach (var field in new[] { "ReferenceOutputAssembly", "BuildReference", "Private", "Targets", "SetConfiguration", "SetPlatform",
                        "SetTargetFramework", "AdditionalProperties", "Properties", "GlobalPropertiesToRemove", "SkipGetTargetFrameworkProperties", "Version", "Aliases" })
                    {
                        var value = item.GetMetadataValue(field);
                        if (!string.IsNullOrEmpty(value)) declaration.Metadata[field] = value;
                    }
                    var hint = item.GetMetadataValue("HintPath");
                    if (hint.Length > 0) declaration.HintPath = Label(Path.GetFullPath(Path.Combine(project.Directory, hint)));
                    if (kind == "ProjectReference")
                    {
                        var producer = data.Project(input.Root, item.GetMetadataValue("FullPath"));
                        producer.Traversed = true;
                        declaration.Project = producer.Id;
                    }
                    ev.References.Add(declaration);
                }
            }
            ev.References = ev.References.OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Include, StringComparer.Ordinal)
                .ThenBy(r => r.Source, StringComparer.Ordinal).ToList();
            try { ProjectSignals.Collect(project, ev, Label); }
            catch (Exception ex) when (ex is IOException || ex is System.Xml.XmlException || ex is UnauthorizedAccessException)
            {
                ev.Signals.Add(new Signal { Kind = "inspectionUnknown", Source = record.Id, Value = ex.Message });
            }
            return ev;
        }

        private Evaluation Instance(InventoryProject record, CaptureSelection capture, IDictionary<string,string> properties)
        {
            var normalized = new SortedDictionary<string,string>(properties, StringComparer.Ordinal);
            var portable = new SortedDictionary<string,string>(StringComparer.Ordinal);
            foreach (var pair in normalized)
                portable[pair.Key] = Regex.Replace(pair.Value, Regex.Escape(input.Root), _ => "{root}", RegexOptions.IgnoreCase);
            var key = capture.Id + "\n" + record.Id + "\n" + JsonConvert.SerializeObject(portable);
            string id;
            using (var hash = SHA256.Create())
            {
                id = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").ToLowerInvariant();
            }
            if (!instances.TryGetValue(id, out var evaluation))
            {
                evaluation = new Evaluation { Id = id, Selection = capture.Id, GlobalProperties = normalized };
                record.Evaluations.Add(evaluation);
                instances.Add(id, evaluation);
            }
            return evaluation;
        }

        private string Label(string path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return path;
            var prefix = input.Root.TrimEnd('\\') + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? ProjectPaths.Id(input.Root, path) : path.Replace('\\', '/');
        }

        private void Recover(CaptureSelection capture, ProjectCollection collection)
        {
            var globals = new Dictionary<string,string>(capture.GlobalProperties, StringComparer.OrdinalIgnoreCase);
            if (solution == null)
            {
                RecoverProject(data.Project(input.Root,input.Entry), capture, globals, collection);
                return;
            }
            var configuration = new XElement("SolutionConfiguration");
            foreach (var entry in solution.ProjectsInOrder.Where(p => p.ProjectType != SolutionProjectType.SolutionFolder))
            {
                var project = data.Project(input.Root,entry.AbsolutePath);
                var mapping = project.Mappings[capture.Id];
                if (mapping.Configuration != null)
                    configuration.Add(new XElement("ProjectConfiguration", new XAttribute("Project",entry.ProjectGuid),
                        new XAttribute("AbsolutePath",entry.AbsolutePath), new XAttribute("BuildProjectInSolution",mapping.Selected ? "True" : "False"),
                        mapping.Configuration + "|" + mapping.Platform));
            }
            globals["CurrentSolutionConfigurationContents"] = configuration.ToString();
            globals["BuildingSolutionFile"] = "true";
            globals["SolutionDir"] = Path.GetDirectoryName(input.Entry) + "\\";
            globals["SolutionPath"] = input.Entry;
            globals["SolutionName"] = Path.GetFileNameWithoutExtension(input.Entry);
            globals["SolutionFileName"] = Path.GetFileName(input.Entry);
            globals["SolutionExt"] = Path.GetExtension(input.Entry);
            foreach (var project in data.Projects.Where(p => p.SolutionMember && p.Mappings[capture.Id].Selected).ToList())
            {
                var properties = new Dictionary<string,string>(globals, StringComparer.OrdinalIgnoreCase);
                MapConfiguration(properties, project.Mappings[capture.Id]);
                RecoverProject(project, capture, properties, collection);
            }
        }

        private string RecoverProject(InventoryProject record, CaptureSelection capture, Dictionary<string,string> properties,
            ProjectCollection collection, string inheritedFramework = null)
        {
            Evaluation ev = null;
            ProjectInstance project = null;
            try
            {
                if (!string.IsNullOrEmpty(inheritedFramework))
                {
                    // Probe without the consumer's global property, as GetTargetFrameworks does.
                    project = new ProjectInstance(record.Path, properties, null, collection);
                    var inner = project.GetPropertyValue("TargetFrameworks").Split(';')
                        .FirstOrDefault(f => StringComparer.OrdinalIgnoreCase.Equals(f.Trim(), inheritedFramework));
                    if (inner != null)
                    {
                        properties["TargetFramework"] = inner.Trim();
                        project = null;
                    }
                }
                var count = record.Evaluations.Count;
                ev = Instance(record, capture, properties);
                if (record.Evaluations.Count == count) return ev.Id;
                project = project ?? new ProjectInstance(record.Path, properties, null, collection);
            }
            catch (Exception ex) when (ex is InvalidProjectFileException || ex is IOException || ex is UnauthorizedAccessException)
            {
                if (solution == null && record.Path == input.Entry && (!File.Exists(record.Path) || ex is UnauthorizedAccessException ||
                    (ex is InvalidProjectFileException invalid && invalid.ErrorCode == "MSB4025" &&
                     StringComparer.OrdinalIgnoreCase.Equals(invalid.ProjectFile, input.Entry)))) throw;
                ev = ev ?? Instance(record, capture, properties);
                ev.Error = $"Cannot evaluate {record.Id} in {capture.Id}: {ex.Message}";
                return ev.Id;
            }
            Describe(record, capture, project);
            if (ev.Outer)
            {
                foreach (var framework in project.GetPropertyValue("TargetFrameworks").Split(';').Where(s => s.Length > 0))
                    RecoverProject(record, capture, new Dictionary<string,string>(properties, StringComparer.OrdinalIgnoreCase) { ["TargetFramework"] = framework }, collection);
            }
            foreach (var reference in ev.References.Where(r => r.Project != null))
                RecoverReference(capture, collection, project, properties, reference);
            return ev.Id;
        }

        private void RecoverReference(CaptureSelection capture, ProjectCollection collection, ProjectInstance project,
            Dictionary<string,string> properties, Declaration reference)
        {
            var child = data.ById[reference.Project];
            var next = new Dictionary<string,string>(properties, StringComparer.OrdinalIgnoreCase);
            string inheritedFramework = null;
            if (!capture.GlobalProperties.ContainsKey("TargetFramework") &&
                !(reference.Metadata.TryGetValue("SkipGetTargetFrameworkProperties", out var skip) &&
                    StringComparer.OrdinalIgnoreCase.Equals(skip, "true")))
            {
                next.TryGetValue("TargetFramework", out inheritedFramework);
                next.Remove("TargetFramework");
            }
            foreach (var field in new[] { "Properties", "AdditionalProperties", "SetConfiguration", "SetPlatform", "SetTargetFramework" })
                if (reference.Metadata.TryGetValue(field, out var assignments))
                    foreach (var pair in assignments.Split(';').Select(s => s.Split(new[] {'='}, 2)).Where(v => v.Length == 2))
                        next[pair[0].Trim()] = pair[1];
            if (reference.Metadata.TryGetValue("GlobalPropertiesToRemove", out var remove))
                foreach (var key in remove.Split(';').Select(k => k.Trim()))
                {
                    next.Remove(key);
                    if (StringComparer.OrdinalIgnoreCase.Equals(key, "TargetFramework")) inheritedFramework = null;
                }
            if (solution != null && child.Mappings.TryGetValue(capture.Id, out var mapping)) MapConfiguration(next, mapping);
            else if (solution != null && !project.GetPropertyValue("ShouldUnsetParentConfigurationAndPlatform").Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                next.Remove("Configuration");
                next.Remove("Platform");
            }
            if (next.ContainsKey("TargetFramework")) inheritedFramework = null;
            reference.ReferencedEvaluations.Add(RecoverProject(child, capture, next, collection, inheritedFramework));
        }

        private static void MapConfiguration(Dictionary<string,string> properties, SelectionMapping mapping)
        {
            if (mapping.Configuration != null) properties["Configuration"] = mapping.Configuration;
            if (mapping.Platform != null) properties["Platform"] = mapping.Platform;
        }
    }
}
