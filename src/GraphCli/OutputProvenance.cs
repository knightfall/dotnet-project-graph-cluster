using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GraphCli
{
    internal sealed class OutputProvenance
    {
        private readonly CaptureInput input;
        private readonly ILookup<string, Write> writes;
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        public OutputProvenance(CaptureInput input, BuildCapture build)
        {
            this.input = input;
            var events = new List<Write>();
            foreach (var task in build.Tasks.Where(t => t.Succeeded && t.Project.Id != null))
            {
                if (task.Name == "Csc")
                {
                    foreach (var output in task.Parameters.Where(p => p.Name == "OutputAssembly" && !string.IsNullOrWhiteSpace(p.Value)))
                    {
                        events.Add(new Write { Destination = Full(task.Project, output.Value), When = task.End,
                            Operation = task });
                    }
                }
                foreach (var copy in task.Copies)
                {
                    events.Add(new Write { Destination = Full(task.Project, copy.Destination), Source = Full(task.Project, copy.Source),
                        When = task.End, ReadAt = copy.At, Operation = task });
                }
            }
            writes = events.ToLookup(w => w.Destination, Paths);
        }

        public string Full(BuildExecution project, string path)
        {
            return Path.GetFullPath(input.Remap(Path.Combine(Path.GetDirectoryName(project.Path), path)));
        }

        public string Label(string path)
        {
            var prefix = input.Root.TrimEnd('\\') + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? ProjectPaths.Id(input.Root, path) : path.Replace('\\', '/');
        }

        public string LabelMetadata(string value) =>
            string.IsNullOrEmpty(value) || !Path.IsPathRooted(value) ? value : Label(input.Remap(value));

        public Attribution Match(string path, long before, long until) => Match(path, before, until, new HashSet<string>(Paths));

        private Attribution Match(string path, long before, long until, HashSet<string> chain)
        {
            if (!chain.Add(path)) return new Attribution();
            try
            {
                var history = writes[path].Where(w => w.Operation.Start < until).OrderByDescending(w => w.When).ToList();
                if (history.Count == 0) return new Attribution { SourcePath = path };
                if (history.Select(w => w.Source ?? w.Operation.Project.Id).Distinct(Paths).Count() != 1)
                    return new Attribution();
                if (history[0].When >= before) return new Attribution();

                var last = history[0];
                if (last.Source == null) return new Attribution { Owner = last.Operation.Project };
                var source = Match(last.Source, last.ReadAt, last.ReadAt, chain);
                if (source.Owner != null || source.SourcePath != null)
                    source.Hops.Add($"{last.Operation.Key} Copy {Label(last.Source)} → {Label(last.Destination)}");
                return source;
            }
            finally { chain.Remove(path); }
        }

        private sealed class Write
        {
            public string Source, Destination;
            public long When, ReadAt;
            public BuildTask Operation;
        }

        public sealed class Attribution
        {
            public BuildExecution Owner;
            public string SourcePath;
            public List<string> Hops = new List<string>();
        }
    }
}
