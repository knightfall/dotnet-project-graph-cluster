using System;
using System.Collections.Generic;
using System.Linq;

namespace GraphCli
{
    internal sealed class DirectedGraph
    {
        private readonly Dictionary<string, List<string>> successors;
        private readonly Dictionary<string, List<string>> predecessors;
        public IEnumerable<string> Nodes => successors.Keys.OrderBy(k => k, StringComparer.Ordinal);
        public IReadOnlyList<string> After(string id) => successors[id];
        public IReadOnlyList<string> Before(string id) => predecessors[id];

        public DirectedGraph(IEnumerable<string> nodes, IEnumerable<(string From, string To)> edges)
        {
            var ids = nodes.Distinct(StringComparer.Ordinal).ToList();
            successors = ids.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
            predecessors = ids.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
            foreach (var edge in edges.Distinct().OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal))
            {
                successors[edge.From].Add(edge.To);
                predecessors[edge.To].Add(edge.From);
            }
        }

        public Dictionary<string, string> Walk(IEnumerable<string> roots, bool reverse = false)
        {
            var parents = new Dictionary<string, string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            foreach (var root in roots.Distinct().OrderBy(x => x, StringComparer.Ordinal))
            {
                parents.Add(root, null);
                pending.Enqueue(root);
            }
            while (pending.Count > 0)
            {
                var current = pending.Dequeue();
                foreach (var next in reverse ? Before(current) : After(current))
                {
                    if (parents.ContainsKey(next)) continue;
                    parents.Add(next, current);
                    pending.Enqueue(next);
                }
            }
            return parents;
        }

        public static string[] PathTo(Dictionary<string, string> parents, string destination)
        {
            var path = new Stack<string>();
            for (var step = destination; step != null; step = parents[step]) path.Push(step);
            return path.ToArray();
        }

        public IEnumerable<string[]> Cycles()
        {
            // Two iterative DFS passes find the strongly connected components.
            var finishOrder = new Stack<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in Nodes)
            {
                if (seen.Contains(root)) continue;
                var pending = new Stack<(string Node, bool Visited)>();
                pending.Push((root, false));
                while (pending.Count > 0)
                {
                    var step = pending.Pop();
                    if (step.Visited)
                    {
                        finishOrder.Push(step.Node);
                        continue;
                    }
                    if (!seen.Add(step.Node)) continue;
                    pending.Push((step.Node, true));
                    foreach (var next in After(step.Node).Reverse()) pending.Push((next, false));
                }
            }

            seen.Clear();
            foreach (var root in finishOrder)
            {
                if (!seen.Add(root)) continue;
                var pending = new Stack<string>();
                var group = new List<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    var id = pending.Pop();
                    group.Add(id);
                    foreach (var previous in Before(id))
                        if (seen.Add(previous)) pending.Push(previous);
                }
                if (group.Count > 1 || After(root).Contains(root))
                    yield return group.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            }
        }

        public string[] CycleWitness(string[] component)
        {
            var first = component[0];
            var next = After(first).First(id => component.Contains(id));
            return next == first ? new[] { first, first } : new[] { first }.Concat(PathTo(Walk(new[] { next }), first)).ToArray();
        }

        public Dictionary<string, int> Waves()
        {
            var waves = Nodes.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
            var remaining = Nodes.ToDictionary(id => id, id => Before(id).Count, StringComparer.Ordinal);
            var ready = new Queue<string>(Nodes.Where(id => remaining[id] == 0));
            var processed = 0;
            while (ready.Count > 0)
            {
                var id = ready.Dequeue();
                processed++;
                foreach (var next in After(id))
                {
                    waves[next] = Math.Max(waves[next], waves[id] + 1);
                    if (--remaining[next] == 0) ready.Enqueue(next);
                }
            }
            if (processed != waves.Count) throw new InvalidOperationException("Cannot calculate waves for a cyclic graph.");
            return waves;
        }

        public Dictionary<string, int> AlapWaves() => AlapWaves(Waves());

        public Dictionary<string, int> Slack()
        {
            var asap = Waves();
            return AlapWaves(asap).ToDictionary(p => p.Key, p => p.Value - asap[p.Key], StringComparer.Ordinal);
        }

        private Dictionary<string, int> AlapWaves(Dictionary<string, int> asap)
        {
            var depth = asap.Values.DefaultIfEmpty(0).Max();
            var latest = Nodes.ToDictionary(id => id, _ => depth, StringComparer.Ordinal);
            foreach (var id in Nodes.OrderByDescending(id => asap[id]))
                if (After(id).Count > 0) latest[id] = After(id).Min(next => latest[next]) - 1;
            return latest;
        }

        public DirectedGraph TransitiveReduction()
        {
            var waves = Waves();
            var reachable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var edges = new List<(string From, string To)>();
            foreach (var from in Nodes.OrderByDescending(id => waves[id]))
            {
                var covered = new HashSet<string>(StringComparer.Ordinal);
                // Any alternate path must start at an earlier wave than its destination.
                foreach (var to in After(from).OrderBy(id => waves[id]))
                {
                    if (!covered.Add(to)) continue;
                    edges.Add((from, to));
                    covered.UnionWith(reachable[to]);
                }
                reachable.Add(from, covered);
            }
            return new DirectedGraph(Nodes, edges);
        }

        public IEnumerable<string[]> WeaklyConnectedComponents(IEnumerable<string> subset)
        {
            var remaining = new SortedSet<string>(subset, StringComparer.Ordinal);
            while (remaining.Count > 0)
            {
                var root = remaining.Min;
                remaining.Remove(root);
                var pending = new Queue<string>();
                pending.Enqueue(root);
                var component = new List<string>();
                while (pending.Count > 0)
                {
                    var id = pending.Dequeue();
                    component.Add(id);
                    foreach (var adjacent in Before(id).Concat(After(id)))
                        if (remaining.Remove(adjacent)) pending.Enqueue(adjacent);
                }
                yield return component.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            }
        }
    }
}
