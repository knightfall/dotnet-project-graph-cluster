using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace GraphCli
{
    internal sealed class InventoryData
    {
        internal readonly SortedDictionary<string, InventoryProject> ById = new SortedDictionary<string, InventoryProject>(StringComparer.Ordinal);
        public IEnumerable<InventoryProject> Projects => ById.Values;
        public string EntryPoint, Mode, ConsumerVisibility;
        public List<SolutionRequirement> SolutionDependencies = new List<SolutionRequirement>();
        public List<string> Diagnostics = new List<string>();

        public InventoryProject Project(string root, string path)
        {
            path = Path.GetFullPath(path);
            var id = ProjectPaths.Id(root, path);
            if (!ById.TryGetValue(id, out var result))
            {
                result = new InventoryProject { Id = id, Path = path, Name = System.IO.Path.GetFileNameWithoutExtension(path) };
                ById.Add(id, result);
            }
            return result;
        }

        public string ToJson() => JsonConvert.SerializeObject(this, Formatting.Indented,
            new JsonSerializerSettings { ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() } });

        public JObject ToWorkerDocument()
        {
            var document = JObject.FromObject(this);
            document["Paths"] = new JObject(Projects.Select(project => new JProperty(project.Id, project.Path)));
            return document;
        }

        public static InventoryData FromWorkerDocument(JObject document)
        {
            var result = new InventoryData
            {
                EntryPoint = (string)document["EntryPoint"], Mode = (string)document["Mode"],
                ConsumerVisibility = (string)document["ConsumerVisibility"],
                SolutionDependencies = document["SolutionDependencies"].ToObject<List<SolutionRequirement>>(),
                Diagnostics = document["Diagnostics"].ToObject<List<string>>()
            };
            foreach (var project in document["Projects"].ToObject<InventoryProject[]>())
            {
                project.Path = (string)document["Paths"][project.Id] ?? throw new InvalidDataException($"Missing worker path for '{project.Id}'.");
                foreach (var evaluation in project.Evaluations)
                    evaluation.GlobalProperties = new SortedDictionary<string, string>(evaluation.GlobalProperties, StringComparer.Ordinal);
                result.ById.Add(project.Id, project);
            }
            return result;
        }
    }

    internal sealed class InventoryProject
    {
        internal string Path;
        public string Id, Name, SolutionFolder, SolutionType;
        public bool SolutionMember, Traversed;
        public SortedDictionary<string, SelectionMapping> Mappings = new SortedDictionary<string, SelectionMapping>(StringComparer.Ordinal);
        public List<Evaluation> Evaluations = new List<Evaluation>();
    }

    internal sealed class SelectionMapping
    {
        public bool Selected;
        public string Configuration, Platform;
    }

    internal sealed class SolutionRequirement
    {
        public string Prerequisite, Consumer, Selection, Source;
        public bool Applicable;
    }

    internal sealed class Evaluation
    {
        public string Id, Selection, Configuration, Platform, Framework, FrameworkMoniker, AssemblyName, OutputType, TargetPath, Style, PackageFormat, Error;
        public bool Outer;
        public SortedDictionary<string,string> GlobalProperties;
        public List<Declaration> References = new List<Declaration>();
        public List<Signal> Signals = new List<Signal>();
    }

    internal sealed class Declaration
    {
        public string Kind, Include, Source, Project, HintPath;
        public SortedDictionary<string,string> Metadata = new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        public List<string> ReferencedEvaluations = new List<string>();
        public List<string> CandidateEvaluations = new List<string>();
    }

    internal sealed class Signal
    {
        public string Kind, Value, Source;
    }
}
