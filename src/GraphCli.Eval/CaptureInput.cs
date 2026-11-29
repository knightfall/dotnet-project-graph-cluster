using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class CaptureInput
    {
        public string File, Root, Entry, OriginalRoot, SourceRevision;
        public JObject Document;
        public List<CaptureSelection> Selections = new List<CaptureSelection>();

        public static CaptureInput Open(string entry, string path)
        {
            var doc = Contracts.Read(path, "capture");
            var root = (string)doc["repositoryRoot"];
            var result = new CaptureInput
            {
                File = Path.GetFullPath(path), Entry = Path.GetFullPath(entry), Document = doc,
                OriginalRoot = (string)doc["captureCheckout"], SourceRevision = (string)doc["sourceRevision"],
                Root = root == null ? ProjectPaths.Root(entry) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), root))
            };
            result.CheckEntry((string)doc["entryPoint"]);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in doc["captures"] as JArray ?? new JArray())
            {
                var capture = item.ToObject<CaptureSelection>();
                if (capture == null || string.IsNullOrWhiteSpace(capture.Id) || !seen.Add(capture.Id) ||
                    string.IsNullOrWhiteSpace(capture.Configuration) || string.IsNullOrWhiteSpace(capture.Platform))
                    throw new InvalidDataException($"Each capture in {path} needs a unique id, configuration and platform.");
                result.CheckEntry(capture.EntryPoint);
                var properties = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in capture.GlobalProperties ?? new SortedDictionary<string, string>())
                    properties.Add(pair.Key, result.Remap(pair.Value));
                foreach (var selection in new[] { "Configuration", "Platform" })
                {
                    var value = selection == "Configuration" ? capture.Configuration : capture.Platform;
                    if (properties.TryGetValue(selection, out var effective) && !string.Equals(value, effective, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Capture {capture.Id} disagrees with its {selection} global property.");
                    properties[selection] = value;
                }
                capture.GlobalProperties = properties;
                result.Selections.Add(capture);
            }
            if (seen.Count == 0) throw new InvalidDataException($"No capture selections in {path}.");
            result.Selections.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return result;
        }

        private void CheckEntry(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(Path.Combine(Root, path)), Entry))
                throw new InvalidDataException($"Capture entry '{path}' does not match input '{Entry}' under repository root '{Root}'.");
        }

        public string Remap(string value)
        {
            if (string.IsNullOrEmpty(OriginalRoot) || string.IsNullOrEmpty(value)) return value;
            var prefix = OriginalRoot.TrimEnd('\\', '/').Replace('\\', '/') + "/";
            if (!value.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return value;
            return Path.Combine(Root, value.Substring(prefix.Length).Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar));
        }
    }

    internal sealed class CaptureSelection
    {
        public string Id { get; set; }
        public string EntryPoint { get; set; }
        public string Configuration { get; set; }
        public string Platform { get; set; }
        public string LogPath { get; set; }
        public string Sha256 { get; set; }
        public string[] Targets { get; set; }
        public string[] ImplicitSelectionProperties { get; set; }
        public JObject Toolchain { get; set; }
        public SortedDictionary<string, string> GlobalProperties { get; set; }
    }
}
