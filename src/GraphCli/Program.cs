using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal static class Program
    {
        private const string Usage = @"msbuild-graph plan <input.sln|input.csproj> --manifest <file> --max-batch-size <n> --phase <runtime|format> --out <dir> [--target <project> ...] [--strategy <greedy|islands>] [--emit-slnf]
msbuild-graph validate --graph <file> --plan <file> [--out <dir> [--emit-slnf]]
msbuild-graph check-agreed --baseline-graph <file> --baseline-plan <file> --candidate-graph <file>
msbuild-graph inventory <input.sln|input.csproj> --manifest <file>
msbuild-graph evidence <input.sln|input.csproj> --manifest <file>
msbuild-graph graph <input.sln|input.csproj> --manifest <file> --phase <runtime|format> --max-batch-size <n> [--target <project> ...]
msbuild-graph probe <project.csproj> [project.csproj ...]
Exit codes: 0 success, 2 invocation/input failure, 3 invalid plan, 4 valid plan with review items.";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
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
                        var options = Options(args, 2, "--manifest", "--max-batch-size", "--phase", "--out", "--target", "--strategy", "--emit-slnf");
                        var phase = Required(options, "--phase");
                        if (phase != "runtime" && phase != "format") throw new ArgumentException("Use --phase runtime or format.");
                        if (!int.TryParse(Required(options, "--max-batch-size"), NumberStyles.None, CultureInfo.InvariantCulture, out var cap) || cap < 1)
                            throw new ArgumentException("--max-batch-size requires a positive integer.");
                        string destination = args[0] == "plan" ? ReportExport.NewDestination(Required(options,"--out")) : null;
                        if (args[0] == "graph" && options.ContainsKey("--out"))
                            throw new ArgumentException("The graph command writes JSON to stdout.");
                        var emitFilters = options.ContainsKey("--emit-slnf");
                        if (emitFilters && args[0] != "plan") throw new ArgumentException("--emit-slnf requires the plan command or validate --out.");
                        var strategy = "greedy";
                        if (options.TryGetValue("--strategy", out var strategyValue))
                        {
                            if (args[0] != "plan") throw new ArgumentException("--strategy requires the plan command.");
                            strategy = strategyValue.Single();
                            if (strategy != "greedy" && strategy != "islands")
                                throw new ArgumentException("Use --strategy greedy or islands.");
                        }
                        if (options.ContainsKey("--target") && !input.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException("--target requires a solution input.");
                        var manifestPath = Path.GetFullPath(Required(options, "--manifest"));
                        var graphInput = CaptureInput.Open(input, manifestPath);
                        toolset = Toolset.Register();
                        var targetIds = Array.Empty<string>();
                        if (options.TryGetValue("--target", out var targets))
                            targetIds = Toolset.FindTargets(input, graphInput.Root, targets);
                        Console.Error.WriteLine(toolset);
                        var timer = Stopwatch.StartNew();
                        var graphInventory = InventoryReader.Read(graphInput);
                        var inventorySeconds = timer.Elapsed.TotalSeconds;
                        timer.Restart();
                        var graphEvidence = BuildEvidence.Read(graphInput, graphInventory);
                        var evidenceSeconds = timer.Elapsed.TotalSeconds;
                        timer.Restart();
                        var snapshot = SchedulingGraph.Create(graphInventory, graphEvidence, targetIds, phase, cap);
                        var graphSeconds = timer.Elapsed.TotalSeconds;
                        if (args[0] == "graph")
                        {
                            Console.WriteLine(snapshot);
                            return 0;
                        }
                        timer.Restart();
                        var generatedGraph = PlanGraph.Read(snapshot);
                        var proposal = strategy == "islands" ? MsBuildIslands.Generate(snapshot, generatedGraph)
                            : FrontierGreedy.Generate(snapshot, generatedGraph);
                        var metadata = new JObject
                        {
                            ["toolVersion"] = typeof(Program).Assembly.GetName().Version.ToString(),
                            ["toolset"] = toolset, ["capturedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                            ["manifest"] = graphInput.Document.DeepClone(),
                            ["inputRoot"] = graphInput.Root, ["inputEntry"] = graphInput.Entry,
                            ["inventorySeconds"] = inventorySeconds, ["evidenceSeconds"] = evidenceSeconds,
                            ["graphSeconds"] = graphSeconds, ["planningAndValidationSeconds"] = timer.Elapsed.TotalSeconds,
                            ["captureResults"] = JArray.FromObject(graphEvidence.Captures)
                        };
                        SolutionFilterExport.Source solution = null;
                        if (emitFilters && graphInventory.Mode == "solution")
                            solution = new SolutionFilterExport.Source(graphInput.Root, graphInput.Entry);
                        else if (emitFilters)
                            Console.Error.WriteLine("Solution filters require a solution input. Skipping .slnf export.");
                        ReportExport.Write(destination, snapshot, proposal.Plan, generatedGraph, proposal.Validation, proposal.Decisions, metadata, solution);
                        PrintSummary(generatedGraph, proposal.Validation, snapshot, destination);
                        return proposal.Validation.ExitCode;
                    case "validate":
                        var files = Options(args, 1, "--graph", "--plan", "--out", "--emit-slnf");
                        var exportFilters = files.ContainsKey("--emit-slnf");
                        if (exportFilters && !files.ContainsKey("--out"))
                            throw new ArgumentException("--emit-slnf on validate requires --out.");
                        var graphFile = Path.GetFullPath(Required(files, "--graph"));
                        var validatedSnapshot = Contracts.Read(graphFile, "graph");
                        var graph = PlanGraph.Read(validatedSnapshot);
                        var plan = Contracts.Read(Required(files, "--plan"), "plan");
                        var validation = PlanValidator.Validate(graph, plan);
                        foreach (var error in validation.Errors) Console.Error.WriteLine(error);
                        if (validation.Errors.Count == 0)
                        {
                            string reportPath = null;
                            if (files.TryGetValue("--out", out var output))
                            {
                                reportPath = ReportExport.NewDestination(output.Single());
                                var filterSource = exportFilters ? SolutionFilterExport.ForValidation(validatedSnapshot, graphFile) : null;
                                JObject exportMetadata = null;
                                if (filterSource != null)
                                {
                                    toolset = Toolset.Register();
                                    exportMetadata = new JObject { ["inputRoot"] = filterSource.Root, ["inputEntry"] = filterSource.Entry };
                                }
                                ReportExport.Write(reportPath, validatedSnapshot, plan, graph, validation, null, exportMetadata, filterSource);
                            }
                            PrintSummary(graph, validation, validatedSnapshot, reportPath);
                            foreach (var batch in validation.Waves.OrderBy(b => b.Value).ThenBy(b => b.Key, StringComparer.Ordinal))
                            {
                                var needs = validation.Dependencies.Where(d => d.ConsumerBatch == batch.Key).Select(d => d.PrerequisiteBatch);
                                Console.WriteLine($"{batch.Key} (wave {batch.Value}) prerequisites: {string.Join(", ", needs)}");
                            }
                        }
                        return validation.ExitCode;
                    case "check-agreed":
                        var check = Options(args, 1, "--baseline-graph", "--baseline-plan", "--candidate-graph");
                        var accepted = Contracts.Read(Required(check, "--baseline-graph"), "graph");
                        var acceptedPlan = Contracts.Read(Required(check, "--baseline-plan"), "plan");
                        var baseline = PlanGraph.Read(accepted);
                        var schedule = PlanValidator.Validate(baseline, acceptedPlan);
                        if (schedule.ExitCode == 3)
                            throw new InvalidDataException("The baseline plan is invalid: " + string.Join(" ", schedule.Errors));
                        var candidate = Contracts.Read(Required(check, "--candidate-graph"), "graph");
                        var agreement = AgreedPlanCheck.Compare(accepted, baseline, schedule, candidate, PlanGraph.Read(candidate));
                        foreach (var change in agreement.CompatibleChanges) Console.WriteLine("Compatible: " + change);
                        foreach (var review in agreement.Review) Console.WriteLine("Review: " + review);
                        foreach (var violation in agreement.Violations) Console.WriteLine("Violation: " + violation);
                        if (agreement.ExitCode == 0)
                            Console.WriteLine(agreement.CompatibleChanges.Count == 0 ? "The accepted schedule and coverage are unchanged." :
                                "The accepted schedule satisfies the candidate changes.");
                        return agreement.ExitCode;
                    default: throw new ArgumentException("Unknown command. " + Usage);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine((toolset == null ? "" : toolset + Environment.NewLine) + ex.Message);
                return 2;
            }
        }

        private static void PrintSummary(PlanGraph graph, PlanValidation validation, JObject snapshot, string destination)
        {
            Console.WriteLine($"Valid {graph.Phase} plan with {validation.Waves.Count} batches, {validation.Assignments.Count} scheduled projects and {graph.Reviews.Count} review projects.");
            if (snapshot["coverage"] is JArray coverage)
            {
                var counts = coverage.GroupBy(c => (string)c["status"]).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => $"{g.Count()} {g.Key}");
                Console.WriteLine("Capture coverage: " + string.Join(", ", counts));
            }
            if (destination != null) Console.WriteLine($"Reports written to {destination}");
        }

        private static string Input(string value, params string[] extensions)
        {
            if (!extensions.Contains(Path.GetExtension(value), StringComparer.OrdinalIgnoreCase) || !File.Exists(value))
                throw new ArgumentException($"Expected an existing {string.Join(" or ", extensions)} input at '{value}'.");
            return Path.GetFullPath(value);
        }

        private static Dictionary<string, List<string>> Options(string[] args, int start, params string[] names)
        {
            var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (int i = start; i < args.Length;)
            {
                var key = args[i++];
                if (!names.Contains(key) || key != "--target" && values.ContainsKey(key))
                    throw new ArgumentException($"Unknown or repeated option '{key}'.");
                if (!values.TryGetValue(key, out var entries))
                    values.Add(key, entries = new List<string>());
                if (key == "--emit-slnf") continue;
                if (i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                    throw new ArgumentException($"Supply a value for {key}.");
                entries.Add(args[i++]);
            }
            return values;
        }

        private static string Required(Dictionary<string, List<string>> options, string key)
        {
            if (!options.TryGetValue(key, out var value)) throw new ArgumentException($"Missing required option {key}.");
            return value.Single();
        }
    }
}
