using System;
using System.Linq;
using System.Text;

namespace GraphCli
{
    internal sealed partial class ReportExport
    {
        private DirectedGraph BatchTopology() => new DirectedGraph(batches.Keys,
            validation.Dependencies.Select(edge => (edge.PrerequisiteBatch, edge.ConsumerBatch)));

        private string[] BatchRisks(string id) => Members(id).SelectMany(project => Entries(projectRows[project], "risks"))
            .Select(risk => Field(risk, "kind")).Where(kind => kind.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderBy(kind => kind, StringComparer.Ordinal).ToArray();

        private string Graphviz()
        {
            var full = BatchTopology();
            var reduced = full.TransitiveReduction();
            var slack = full.Slack();
            var keys = reduced.Nodes.Select((id, position) => (id, key: "batch_" + Number(position)))
                .ToDictionary(pair => pair.id, pair => pair.key, StringComparer.Ordinal);
            var dot = new StringBuilder();
            void Line(string text) => dot.Append(text).Append('\n');

            Line("digraph BatchRoadmap {");
            Line("  graph [rankdir=LR, newrank=true, splines=polyline, concentrate=true, bgcolor=\"transparent\", fontname=\"Inter, Segoe UI, Helvetica, Arial, sans-serif\", fontsize=10];");
            Line("  node [shape=box, fontname=\"Inter, Segoe UI, Helvetica, Arial, sans-serif\", fontsize=10, margin=\"0.13,0.09\"];");
            Line("  edge [arrowsize=0.65];");
            foreach (var wave in BatchIds.GroupBy(id => validation.Waves[id]))
            {
                var number = Number(wave.Key);
                Line($"  subgraph cluster_wave_{number} {{");
                Line($"    label=\"Wave {number}\"; rank=same; color=\"#CBD5E1\"; style=\"rounded\";");
                Line($"    wave_{number} [shape=point, width=0, style=invis];");
                foreach (var id in wave.OrderBy(id => id, StringComparer.Ordinal))
                {
                    var members = Members(id).ToArray();
                    var risks = BatchRisks(id);
                    var name = Field(projectRows[members[0]], "name");
                    if (name.Length == 0) name = members[0];
                    if (members.Length > 1) name += " (+" + Number(members.Length - 1) + ")";
                    var label = $"{id} · {name}\n{Number(members.Length)} proj · {Number(impacts[id].Consumers.Count)} downstream";
                    var warnings = risks.ToList();
                    if (impacts[id].AddedWaits.Count > 0) warnings.Add("+" + Number(impacts[id].AddedWaits.Count) + " waits");
                    if (warnings.Count > 0) label += "\n" + string.Join(" / ", warnings);
                    var palette = risks.Length == 0 ? ("#ECFDF5", "#059669", "#065F46") : graph.Phase == "runtime" ?
                        ("#FEF2F2", "#DC2626", "#991B1B") : ("#FFFBEB", "#D97706", "#92400E");
                    var bold = BatchKind(id) == "boundary" ? ",bold" : "";
                    var width = bold.Length > 0 ? 2 : 1;
                    Line($"    {keys[id]} [label={DotString(label)}, style=\"filled,rounded{bold}\", penwidth={width}, " +
                        $"fillcolor=\"{palette.Item1}\", color=\"{palette.Item2}\", fontcolor=\"{palette.Item3}\"];");
                }
                Line("  }");
                if (wave.Key > 0) Line($"  wave_{Number(wave.Key - 1)} -> wave_{number} [style=invis, weight=100];");
            }
            foreach (var from in reduced.Nodes)
            foreach (var to in reduced.After(from))
            {
                var critical = slack[from] == 0 && slack[to] == 0 && validation.Waves[to] == validation.Waves[from] + 1;
                var attributes = critical ? "color=\"#EA580C\", penwidth=2.0" : "color=\"#94A3B8\", penwidth=1.1";
                Line($"  {keys[from]} -> {keys[to]} [{attributes}];");
            }
            if (graph.Reviews.Count > 0)
            {
                var causes = Index(snapshot, "causes");
                var counts = graph.Reviews.Values.SelectMany(ids => ids).GroupBy(id => id).OrderBy(group => group.Key, StringComparer.Ordinal);
                Line("  subgraph cluster_review {");
                Line($"    label=\"Review · {Number(graph.Reviews.Count)} projects\"; color=\"#6B7280\"; style=\"rounded,dashed\";");
                var next = 0;
                foreach (var cause in counts)
                {
                    var kind = causes.TryGetValue(cause.Key, out var details) ? Field(details, "kind") : cause.Key;
                    var label = $"{kind}\n{Number(cause.Count())} affected projects";
                    Line($"    review_{Number(next++)} [label={DotString(label)}, style=\"filled,dashed\", " +
                        "fillcolor=\"#F3F4F6\", color=\"#6B7280\", fontcolor=\"#374151\"];");
                }
                Line("  }");
            }
            Line("}");
            return dot.ToString();
        }

        private static string DotString(string value)
        {
            var output = new StringBuilder("\"");
            foreach (var character in value.Replace("\r\n", "\n").Replace('\r', '\n'))
            {
                switch (character)
                {
                    case '"': output.Append("\\\""); break;
                    case '\\': output.Append("\\\\"); break;
                    case '\n': output.Append("\\n"); break;
                    default: output.Append(char.IsControl(character) ? ' ' : character); break;
                }
            }
            return output.Append('"').ToString();
        }
    }
}
