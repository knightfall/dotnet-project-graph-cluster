using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    public static class Contracts
    {
        public static JObject Read(string path, string kind)
        {
            using (var input = File.OpenText(path))
            using (var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None })
            {
                var doc = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new InvalidDataException($"Unexpected trailing data in {path}.");
                if (doc["schemaVersion"]?.Type != JTokenType.Integer || (int)doc["schemaVersion"] != 1 ||
                    !string.Equals((string)doc["kind"], kind, StringComparison.Ordinal))
                    throw new InvalidDataException($"Expected {kind} schemaVersion 1 in {path}. Regenerate with a compatible CLI.");
                return doc;
            }
        }

        // Graph arrays are sets. Batch membership order lives exclusively in the plan.
        private static JToken Canonical(JToken node)
        {
            if (node is JObject obj)
                return new JObject(obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => new JProperty(p.Name, Canonical(p.Value))));
            if (node is JArray array)
            {
                var elements = array.Select(Canonical);
                // Witness paths and copy chains encode traversal order.
                if (node.Parent is JProperty property &&
                    (property.Name == "path" || property.Name == "witness" || property.Name == "copies"))
                    return new JArray(elements);
                return new JArray(elements.OrderBy(i => i.ToString(Formatting.None), StringComparer.Ordinal));
            }
            return node.DeepClone();
        }

        public static string Fingerprint(JObject graph)
        {
            var content = (JObject)graph.DeepClone();
            content.Remove("fingerprint");
            using (var hash = SHA256.Create())
            {
                var bytes = Encoding.UTF8.GetBytes(Canonical(content).ToString(Formatting.None));
                return "sha256:" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
