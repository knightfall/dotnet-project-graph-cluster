using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GraphCli
{
    internal static class Program
    {
        private const string Usage = @"msbuild-graph plan <input.sln|input.csproj> --manifest <file> --max-batch-size <n> --phase <runtime|format> --out <dir> [--target <project>]
msbuild-graph validate --graph <file> --plan <file>
msbuild-graph inventory <input.sln|input.csproj> --manifest <file>
msbuild-graph evidence <input.sln|input.csproj> --manifest <file>
msbuild-graph graph <input.sln|input.csproj> --manifest <file> --phase <runtime|format> --max-batch-size <n> [--target <project>]
msbuild-graph probe <project.csproj> [project.csproj ...]
Exit codes: 0 success, 2 invocation/input failure, 3 invalid plan, 4 valid plan with review items.";

        private static int Main(string[] args)
        {
            string toolset = null;
            try
            {
                if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
                {
                    Console.WriteLine(Usage);
                    return 0;
                }
                if (args.Length == 0) throw new ArgumentException(Usage);
                switch (args[0])
                {
                    case "inventory":
                    case "evidence":
                        if (args.Length < 2) throw new ArgumentException(Usage);
                        var source = Input(args[1], ".sln", ".csproj");
                        var inventoryOptions = Options(args, 2, "--manifest");
                        var captureInput = CaptureInput.Open(source, Required(inventoryOptions, "--manifest"));
                        toolset = Toolset.Register();
                        Console.Error.WriteLine(toolset);
                        var inventory = InventoryReader.Read(captureInput);
                        Console.WriteLine(args[0] == "inventory" ? inventory.ToJson() : BuildEvidence.Read(captureInput, inventory).ToJson());
                        return 0;
                    case "probe":
                        if (args.Length < 2) throw new ArgumentException("Specify a project path for probe.");
                        var paths = args.Skip(1).Select(p => Input(p, ".csproj")).ToArray();
                        toolset = Toolset.Register();
                        Console.WriteLine(toolset);
                        Toolset.Probe(paths);
                        return 0;
                    case "plan":
                    case "graph":
                        if (args.Length < 2) throw new ArgumentException(Usage);
                        var input = Input(args[1], ".sln", ".csproj");
                        var options = Options(args, 2, "--manifest", "--max-batch-size", "--phase", "--out", "--target");
                        var phase = Required(options, "--phase");
                        if (phase != "runtime" && phase != "format") throw new ArgumentException("Use --phase runtime or format.");
                        if (!int.TryParse(Required(options, "--max-batch-size"), NumberStyles.None, CultureInfo.InvariantCulture, out var cap) || cap < 1)
                            throw new ArgumentException("--max-batch-size requires a positive integer.");
                        if (args[0] == "plan") Required(options, "--out");
                        var manifestPath = Path.GetFullPath(Required(options, "--manifest"));
                        var manifest = Contracts.Read(manifestPath, "capture");
                        var root = (string)manifest["repositoryRoot"];
                        root = root == null ? ProjectPaths.Root(input) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifestPath), root));
                        string targetId = null;
                        if (options.TryGetValue("--target", out var target))
                        {
                            if (!input.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("--target requires a solution input.");
                            toolset = Toolset.Register();
                            targetId = Toolset.FindTarget(input, root, target);
                        }
                        if (args[0] == "graph")
                        {
                            var graphInput = CaptureInput.Open(input, manifestPath);
                            if (toolset == null) toolset = Toolset.Register();
                            Console.Error.WriteLine(toolset);
                            var graphInventory = InventoryReader.Read(graphInput);
                            var graphEvidence = BuildEvidence.Read(graphInput, graphInventory);
                            Console.WriteLine(SchedulingGraph.Create(graphInventory, graphEvidence, targetId, phase, cap));
                            return 0;
                        }
                        throw new InvalidOperationException("Plan generation requires the inventory and planner stages (T03–T08).");
                    case "validate":
                        var files = Options(args, 1, "--graph", "--plan");
                        var graph = PlanGraph.Read(Contracts.Read(Required(files, "--graph"), "graph"));
                        var plan = Contracts.Read(Required(files, "--plan"), "plan");
                        var validation = PlanValidator.Validate(graph, plan);
                        foreach (var error in validation.Errors) Console.Error.WriteLine(error);
                        if (validation.Errors.Count == 0)
                        {
                            Console.WriteLine($"Valid {graph.Phase} plan with {validation.Waves.Count} batches and {graph.Reviews.Count} review projects.");
                            foreach (var batch in validation.Waves.OrderBy(b => b.Value).ThenBy(b => b.Key, StringComparer.Ordinal))
                            {
                                var needs = validation.Dependencies.Where(d => d.ConsumerBatch == batch.Key).Select(d => d.PrerequisiteBatch);
                                Console.WriteLine($"{batch.Key} (wave {batch.Value}) prerequisites: {string.Join(", ", needs)}");
                            }
                        }
                        return validation.ExitCode;
                    default: throw new ArgumentException("Unknown command. " + Usage);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine((toolset == null ? "" : toolset + Environment.NewLine) + ex.Message);
                return 2;
            }
        }

        private static string Input(string value, params string[] extensions)
        {
            if (!extensions.Contains(Path.GetExtension(value), StringComparer.OrdinalIgnoreCase) || !File.Exists(value))
                throw new ArgumentException($"Expected an existing {string.Join(" or ", extensions)} input at '{value}'.");
            return Path.GetFullPath(value);
        }

        private static Dictionary<string, string> Options(string[] args, int start, params string[] names)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = start; i < args.Length; i += 2)
            {
                var key = args[i];
                if (!names.Contains(key) || values.ContainsKey(key)) throw new ArgumentException($"Unknown or repeated option '{key}'.");
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--"))
                    throw new ArgumentException($"Supply a value for {key}.");
                values.Add(key, args[i + 1]);
            }
            return values;
        }

        private static string Required(Dictionary<string, string> options, string key)
        {
            if (!options.TryGetValue(key, out var value)) throw new ArgumentException($"Missing required option {key}.");
            return value;
        }
    }
}
