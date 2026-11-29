using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging.StructuredLogger;

namespace GraphCli
{
    internal sealed class BuildCapture
    {
        public readonly List<BuildExecution> Projects = new List<BuildExecution>();
        public readonly List<BuildTask> Tasks = new List<BuildTask>();
        public readonly HashSet<string> ErrorProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Version, Executable;
        public bool? Succeeded;
        public long Bytes;

        public static BuildCapture Read(string path, string digest)
        {
            var capture = new BuildCapture();
            using (var stream = File.OpenRead(path))
            {
                capture.Bytes = stream.Length;
                if (!string.IsNullOrWhiteSpace(digest))
                {
                    using (var sha = SHA256.Create())
                    {
                        var actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                        if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Binlog SHA-256 differs from its manifest.");
                    }
                    stream.Position = 0;
                }
                capture.ReadEvents(stream);
            }
            return capture;
        }

        private void ReadEvents(Stream stream)
        {
            var projects = new Dictionary<string, BuildExecution>(StringComparer.Ordinal);
            var tasks = new Dictionary<string, BuildTask>(StringComparer.Ordinal);
            var targets = new Dictionary<string, string>(StringComparer.Ordinal);
            long sequence = 0;
            foreach (var record in BinaryLog.ReadRecords(stream))
            {
                var entry = record.Args;
                if (entry == null) continue;
                sequence++;
                var context = entry.BuildEventContext;
                if (entry is BuildFinishedEventArgs finished) Succeeded = finished.Succeeded;
                if (entry is BuildMessageEventArgs message && message.Message != null)
                {
                    if (Version == null && message.Message.StartsWith("MSBuild version = ", StringComparison.Ordinal))
                        Version = message.Message.Split('"').Skip(1).FirstOrDefault()?.Split('+')[0];
                    if (Executable == null && message.Message.StartsWith("MSBuild executable path = ", StringComparison.Ordinal))
                        Executable = message.Message.Split('"').Skip(1).FirstOrDefault();
                }
                if (entry is BuildErrorEventArgs)
                {
                    ErrorProjects.Add(context != null && projects.TryGetValue(ProjectKey(context), out var ownerProject)
                        ? ownerProject.Path : null);
                }
                if (context == null) continue;

                var projectKey = ProjectKey(context);
                var taskKey = TaskKey(context);
                if (entry is ProjectStartedEventArgs started && !string.IsNullOrWhiteSpace(started.ProjectFile))
                {
                    var project = new BuildExecution
                    {
                        Key = projectKey, Path = started.ProjectFile, Targets = started.TargetNames ?? "",
                        Parent = started.ParentProjectBuildEventContext == null ? null : TaskKey(started.ParentProjectBuildEventContext),
                        Properties = started.GlobalProperties == null
                            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(started.GlobalProperties, StringComparer.OrdinalIgnoreCase)
                    };
                    if (started.Properties != null)
                        foreach (var property in started.Properties.OfType<DictionaryEntry>())
                            if (property.Key is string key && property.Value is string value &&
                                (key.Equals("Configuration", StringComparison.OrdinalIgnoreCase) ||
                                 key.Equals("Platform", StringComparison.OrdinalIgnoreCase)))
                                project.SelectionProperties[key] = value;
                    Projects.Add(project);
                    projects[projectKey] = project;
                }
                else if (entry is ProjectFinishedEventArgs ended && projects.TryGetValue(projectKey, out var project))
                    project.Succeeded = ended.Succeeded;
                else if (entry is TargetStartedEventArgs target)
                    targets[TargetKey(context)] = target.TargetName;
                else if (entry is TaskStartedEventArgs task && projects.TryGetValue(projectKey, out var owner))
                {
                    targets.TryGetValue(TargetKey(context), out var targetName);
                    var observed = new BuildTask { Key = taskKey, Project = owner, Name = task.TaskName, Target = targetName, Start = sequence };
                    Tasks.Add(observed);
                    tasks[taskKey] = observed;
                }
                else if (tasks.TryGetValue(taskKey, out var observed))
                {
                    if (entry is TaskFinishedEventArgs done)
                    {
                        observed.Succeeded = done.Succeeded;
                        observed.End = sequence;
                    }
                    else if (entry is TaskParameterEventArgs parameter && IsRelevantParameter(observed.Name, parameter))
                    {
                        foreach (var item in parameter.Items ?? new object[0])
                        {
                            var value = item as ITaskItem;
                            observed.Parameters.Add(new BuildParameter
                            {
                                Name = parameter.ParameterName ?? parameter.ItemType,
                                ItemType = parameter.ItemType, Output = parameter.Kind == TaskParameterMessageKind.TaskOutput,
                                Value = value?.ItemSpec ?? item.ToString(),
                                OriginalItem = value?.GetMetadata("OriginalItemSpec"),
                                ResolvedFrom = value?.GetMetadata("ResolvedFrom"),
                                SourceTarget = value?.GetMetadata("ReferenceSourceTarget")
                            });
                        }
                    }
                    else if (entry is BuildMessageEventArgs copy && observed.Name == "Copy" &&
                        copy.Message.StartsWith("Copying file from \"", StringComparison.Ordinal))
                    {
                        // Task messages describe actual copies. The task can also log a
                        // destination for skipped copies, so parameters alone are insufficient.
                        var paths = copy.Message.Split('"');
                        if (paths.Length >= 5) observed.Copies.Add(new BuildCopy
                        {
                            Source = paths[1], Destination = paths[3], At = sequence, Task = observed
                        });
                    }
                }
            }
        }

        private static string ProjectKey(BuildEventContext context) => $"{context.NodeId}/{context.ProjectContextId}";
        private static string TargetKey(BuildEventContext context) => $"{ProjectKey(context)}/{context.TargetId}";
        private static string TaskKey(BuildEventContext context) => $"{TargetKey(context)}/{context.TaskId}";

        private static bool IsRelevantParameter(string task, TaskParameterEventArgs args)
        {
            if (task == "Csc") return args.ParameterName == "OutputAssembly" || args.ItemType == "OutputAssembly";
            if (task != "ResolveAssemblyReference" || args.Kind != TaskParameterMessageKind.TaskOutput) return false;
            return (args.ParameterName ?? args.ItemType ?? "").IndexOf("Resolved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (args.ItemType ?? "").IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    internal sealed class BuildExecution
    {
        public string Path, Key, Parent, Targets, Id;
        public bool? Succeeded;
        public Dictionary<string, string> Properties;
        public readonly Dictionary<string, string> SelectionProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Evaluation Evaluation;
    }

    internal sealed class BuildTask
    {
        public string Key, Name, Target;
        public long Start, End;
        public bool Succeeded;
        public BuildExecution Project;
        public List<BuildParameter> Parameters = new List<BuildParameter>();
        public List<BuildCopy> Copies = new List<BuildCopy>();
    }

    internal sealed class BuildParameter
    {
        public string Name, ItemType, Value, OriginalItem, ResolvedFrom, SourceTarget;
        public bool Output;
    }

    internal sealed class BuildCopy
    {
        public string Source, Destination;
        public long At;
        public BuildTask Task;
    }
}
