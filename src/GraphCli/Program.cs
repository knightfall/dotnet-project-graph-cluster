using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal static class Program
    {
        internal static string InformationalVersion { get; } =
            typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;

        private const string Usage = @"project-graph plan <input.sln|input.csproj> (--manifest <file>|--capture|--binlog <file> ...) --max-batch-size <n> --phase <runtime|format> --out <dir> [--target <project> ...] [--strategy <greedy|islands>] [--emit-slnf]
project-graph capture <input.sln|input.csproj> --out <dir> [--host <auto|msbuild|dotnet>] [--from-binlog <file> ...]
  [--msbuild <path>] [--dotnet <path>] [--configuration <cfg>] [--platform <plat>] [--selection <Config|Platform> ...]
  [--target <project> ...] [--build-target <name>] [--property <Key=Value> ...] [--msbuild-arg <arg> ...]
  [--restore [--restore-tool <auto|msbuild|dotnet|nuget>] [--nuget <path>]] [--max-cpu <n>] [--verbosity <q|m|n|d|diag>] [--allow-failed-build]
project-graph validate --graph <file> --plan <file> [--out <dir> [--emit-slnf]]
  plan/validate --out: [--emit-sln] [--emit-slnx] [--sln-group <batch|wave|cone> ...] [--sln-scope <closure|members>]
  [--sln-path-base <dir>] [--sln-prefix <prefix>] [--sln-flatten-folders] [--sln-exclude-tests]
project-graph check-agreed --baseline-graph <file> --baseline-plan <file> --candidate-graph <file>
project-graph inventory <input.sln|input.csproj> --manifest <file>
project-graph evidence <input.sln|input.csproj> --manifest <file>
project-graph graph <input.sln|input.csproj> (--manifest <file>|--capture|--binlog <file> ...) --phase <runtime|format> --max-batch-size <n> [--target <project> ...]
  plan/graph --capture accept capture build options and --capture-out <dir>. --binlog accepts --capture-out <dir>.
project-graph probe <project.csproj> [project.csproj ...]
project-graph --version
  inventory/evidence/graph/plan/probe accept [--eval-host <auto|msbuild|dotnet>] [--msbuild <path>].
Exit codes: 0 success, 2 invocation/input failure, 3 invalid plan, 4 valid plan with review items.";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string toolset = null;
            string temporaryCapture = null;
            try
            {
                if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
                {
                    Console.WriteLine(Usage);
                    return 0;
                }
                if (args.Length == 1 && (args[0] == "--version" || args[0] == "-v" || args[0] == "version"))
                {
                    Console.WriteLine(InformationalVersion);
                    return 0;
                }
                if (args.Length == 0) throw new ArgumentException(Usage);
                switch (args[0])
                {
                    case "capture":
                        if (args.Length < 2) throw new ArgumentException(Usage);
                        var captureEntry = Input(args[1], ".sln", ".csproj");
                        var captureOptions = Options(args, 2, CaptureRunner.OptionNames.Concat(new[] { "--out", "--from-binlog" }).ToArray());
                        var written = new CaptureRunner(captureEntry, captureOptions, "--from-binlog").Run(Required(captureOptions, "--out"));
                        Console.WriteLine("Capture manifest: " + written);
                        var targetFlags = captureOptions.TryGetValue("--target", out var captureTargets) ?
                            string.Concat(captureTargets.Select(t => " --target " + CaptureRunner.Quote(t))) : "";
                        Console.WriteLine($"project-graph plan {CaptureRunner.Quote(captureEntry)} --manifest {CaptureRunner.Quote(written)}" +
                            $"{targetFlags} --phase runtime --max-batch-size 4 --out plan");
                        return 0;
                    case "inventory":
                    case "evidence":
                        if (args.Length < 2) throw new ArgumentException(Usage);
                        var source = Input(args[1], ".sln", ".csproj");
                        var inventoryOptions = Options(args, 2, "--manifest", "--eval-host", "--msbuild");
                        var captureInput = CaptureInput.Open(source, Required(inventoryOptions, "--manifest"));
                        var inventoryHost = EvaluationHost.ForInput(captureInput, Optional(inventoryOptions, "--eval-host", "auto"),
                            FullOptionalPath(inventoryOptions, "--msbuild"));
                        var inventory = inventoryHost.Read(captureInput);
                        toolset = inventoryHost.Banner;
                        Console.Error.WriteLine(toolset);
                        if (args[0] == "evidence") Toolset.RegisterSdk(Path.GetDirectoryName(source));
                        Console.WriteLine(args[0] == "inventory" ? inventory.ToJson() : BuildEvidence.Read(captureInput, inventory).ToJson());
                        return 0;
                    case "probe":
                        if (args.Length < 2) throw new ArgumentException("Specify a project path for probe.");
                        var optionStart = Array.FindIndex(args, 1, value => value.StartsWith("--", StringComparison.Ordinal));
                        if (optionStart < 0) optionStart = args.Length;
                        if (optionStart == 1) throw new ArgumentException("Supply probe project paths before the options.");
                        var paths = args.Skip(1).Take(optionStart - 1).Select(p => Input(p, ".csproj")).ToArray();
                        var probeOptions = Options(args, optionStart, "--eval-host", "--msbuild");
                        var probeHost = EvaluationHost.ForProbe(paths, Optional(probeOptions, "--eval-host", "auto"),
                            FullOptionalPath(probeOptions, "--msbuild"));
                        probeHost.Probe(paths);
                        toolset = probeHost.Banner;
                        return 0;
                    case "plan":
                    case "graph":
                        if (args.Length < 2) throw new ArgumentException(Usage);
                        var input = Input(args[1], ".sln", ".csproj");
                        var options = Options(args, 2, CaptureRunner.OptionNames.Concat(new[] { "--manifest", "--max-batch-size",
                            "--phase", "--out", "--strategy", "--emit-slnf", "--capture", "--capture-out", "--binlog", "--eval-host" })
                            .Concat(SolutionSplitOptions.Names).ToArray());
                        var phase = Required(options, "--phase");
                        if (phase != "runtime" && phase != "format") throw new ArgumentException("Use --phase runtime or format.");
                        if (!int.TryParse(Required(options, "--max-batch-size"), NumberStyles.None, CultureInfo.InvariantCulture, out var cap) || cap < 1)
                            throw new ArgumentException("--max-batch-size requires a positive integer.");
                        string destination = args[0] == "plan" ? ReportExport.NewDestination(Required(options,"--out")) : null;
                        if (args[0] == "graph" && options.ContainsKey("--out"))
                            throw new ArgumentException("The graph command writes JSON to stdout.");
                        var emitFilters = options.ContainsKey("--emit-slnf");
                        if (emitFilters && args[0] != "plan") throw new ArgumentException("--emit-slnf requires the plan command or validate --out.");
                        var splitOptions = SolutionSplitOptions.Read(options, destination != null);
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
                        if (new[] { "--manifest", "--capture", "--binlog" }.Count(options.ContainsKey) != 1)
                            throw new ArgumentException("Specify exactly one of --manifest, --capture, or --binlog.");
                        var buildMode = Optional(options, "--host");
                        var defaultEvalMode = options.ContainsKey("--capture") && (buildMode == "msbuild" || buildMode == "dotnet")
                            ? buildMode : "auto";
                        var evalMode = Optional(options, "--eval-host", defaultEvalMode);
                        var evalMsbuild = options.ContainsKey("--capture") && evalMode == "dotnet" ? null : FullOptionalPath(options, "--msbuild");
                        EvaluationHost.Validate(evalMode, evalMsbuild);
                        string manifestPath;
                        if (options.ContainsKey("--manifest"))
                        {
                            if (options.ContainsKey("--capture-out") || CaptureRunner.OptionNames.Any(key =>
                                key != "--target" && key != "--msbuild" && options.ContainsKey(key)))
                                throw new ArgumentException("Capture options require --capture or --binlog.");
                            manifestPath = Path.GetFullPath(Required(options, "--manifest"));
                        }
                        else
                        {
                            var runner = new CaptureRunner(input, options.ContainsKey("--binlog") ?
                                options.Where(pair => pair.Key != "--msbuild").ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                                : options, "--binlog");
                            var explicitCapture = options.TryGetValue("--capture-out", out var capturePath)
                                ? ReportExport.NewDestination(capturePath.Single()) : null;
                            if (explicitCapture != null && destination != null &&
                                (string.Equals(explicitCapture, destination, StringComparison.OrdinalIgnoreCase) ||
                                 explicitCapture.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                                throw new ArgumentException("--capture-out must be outside --out. Omit it to write the capture under --out/capture.");
                            temporaryCapture = explicitCapture == null ? Path.Combine(destination == null ? Path.GetTempPath() :
                                Path.GetDirectoryName(destination), ".project-graph-capture-" + Guid.NewGuid().ToString("N")) : null;
                            manifestPath = runner.Run(explicitCapture ?? temporaryCapture);
                        }
                        var graphInput = CaptureInput.Open(input, manifestPath);
                        options.TryGetValue("--target", out var targets);
                        var host = EvaluationHost.ForInput(graphInput, evalMode, evalMsbuild, targets);
                        var targetIds = Array.Empty<string>();
                        if (targets != null) targetIds = host.FindTargets(graphInput, targets);
                        var timer = Stopwatch.StartNew();
                        var graphInventory = host.Read(graphInput);
                        toolset = host.Banner;
                        Console.Error.WriteLine(toolset);
                        var inventorySeconds = timer.Elapsed.TotalSeconds;
                        timer.Restart();
                        Toolset.RegisterSdk(Path.GetDirectoryName(input));
                        var graphEvidence = BuildEvidence.Read(graphInput, graphInventory);
                        var evidenceSeconds = timer.Elapsed.TotalSeconds;
                        timer.Restart();
                        var snapshot = SchedulingGraph.Create(graphInventory, graphEvidence, targetIds, phase, cap);
                        var graphSeconds = timer.Elapsed.TotalSeconds;
                        if (args[0] == "graph")
                        {
                            Console.WriteLine(snapshot);
                            if (temporaryCapture != null) Directory.Delete(temporaryCapture, true);
                            return 0;
                        }
                        timer.Restart();
                        var generatedGraph = PlanGraph.Read(snapshot);
                        var proposal = strategy == "islands" ? MsBuildIslands.Generate(snapshot, generatedGraph)
                            : FrontierGreedy.Generate(snapshot, generatedGraph);
                        var metadata = new JObject
                        {
                            ["toolset"] = toolset, ["capturedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                            ["manifest"] = graphInput.Document.DeepClone(),
                            ["inputRoot"] = graphInput.Root, ["inputEntry"] = graphInput.Entry,
                            ["inventorySeconds"] = inventorySeconds, ["evidenceSeconds"] = evidenceSeconds,
                            ["graphSeconds"] = graphSeconds, ["planningAndValidationSeconds"] = timer.Elapsed.TotalSeconds,
                            ["captureResults"] = JArray.FromObject(graphEvidence.Captures)
                        };
                        var sourceInfo = new SolutionFilterExport.Source(graphInput.Root, graphInput.Entry, graphInput.Document["captures"] as JArray);
                        var solution = emitFilters && graphInventory.Mode == "solution" ? sourceInfo : null;
                        if (emitFilters && solution == null)
                            Console.Error.WriteLine("Solution filters require a solution input. Skipping .slnf export.");
                        ReportExport.Write(destination, snapshot, proposal.Plan, generatedGraph, proposal.Validation,
                            proposal.Decisions, metadata, solution, temporaryCapture, sourceInfo, splitOptions);
                        PrintSummary(generatedGraph, proposal.Validation, snapshot, destination);
                        return proposal.Validation.ExitCode;
                    case "validate":
                        var files = Options(args, 1, new[] { "--graph", "--plan", "--out", "--emit-slnf" }
                            .Concat(SolutionSplitOptions.Names).ToArray());
                        var exportFilters = files.ContainsKey("--emit-slnf");
                        if (exportFilters && !files.ContainsKey("--out"))
                            throw new ArgumentException("--emit-slnf on validate requires --out.");
                        var exportSplit = SolutionSplitOptions.Read(files, files.ContainsKey("--out"));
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
                                var splitSource = exportSplit == null ? null : filterSource ??
                                    SolutionFilterExport.ForValidation(validatedSnapshot, graphFile, allowProject: true);
                                JObject exportMetadata = null;
                                var usedSource = filterSource ?? splitSource;
                                if (usedSource != null)
                                {
                                    toolset = Toolset.RegisterSdk(Path.GetDirectoryName(usedSource.Entry));
                                    exportMetadata = new JObject { ["inputRoot"] = usedSource.Root, ["inputEntry"] = usedSource.Entry,
                                        ["captureSelections"] = usedSource.CaptureSelections.DeepClone() };
                                }
                                ReportExport.Write(reportPath, validatedSnapshot, plan, graph, validation, null, exportMetadata,
                                    filterSource, splitSource: splitSource, splitOptions: exportSplit);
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
                if (temporaryCapture != null && Directory.Exists(temporaryCapture))
                    Console.Error.WriteLine($"Capture files retained in '{temporaryCapture}'.");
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
            var repeatable = new[] { "--target", "--selection", "--property", "--msbuild-arg", "--from-binlog", "--binlog", "--sln-group" };
            var flags = new[] { "--emit-slnf", "--capture", "--restore", "--allow-failed-build", "--emit-sln", "--emit-slnx",
                "--sln-flatten-folders", "--sln-exclude-tests" };
            var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (int i = start; i < args.Length;)
            {
                var key = args[i++];
                if (!names.Contains(key) || !repeatable.Contains(key) && values.ContainsKey(key))
                    throw new ArgumentException($"Unknown or repeated option '{key}'.");
                if (!values.TryGetValue(key, out var entries))
                    values.Add(key, entries = new List<string>());
                if (flags.Contains(key)) continue;
                if (i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || key != "--msbuild-arg" && args[i].StartsWith("--", StringComparison.Ordinal))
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

        private static string Optional(Dictionary<string, List<string>> options, string key, string fallback = null) =>
            options.TryGetValue(key, out var values) ? values.Single() : fallback;

        private static string FullOptionalPath(Dictionary<string, List<string>> options, string key)
        {
            var value = Optional(options, key);
            return value == null ? null : Path.GetFullPath(value);
        }
    }
}
