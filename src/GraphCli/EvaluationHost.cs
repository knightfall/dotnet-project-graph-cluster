using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Build.Construction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal sealed class EvaluationHost
    {
        private readonly string directory, desktopExecutable;
        private readonly bool desktop;
        public string Banner { get; private set; }

        private EvaluationHost(string directory, bool desktop, string desktopExecutable)
        {
            this.directory = directory;
            this.desktop = desktop;
            this.desktopExecutable = desktopExecutable;
        }

        private static string WorkerPath => Path.Combine(AppContext.BaseDirectory, "net472-host", "msbuild-graph-net472.exe");

        public static EvaluationHost ForInput(CaptureInput input, string mode, string msbuild, IEnumerable<string> targets = null)
        {
            var directory = Path.GetDirectoryName(input.Entry);
            Validate(mode, msbuild);
            if (mode == "msbuild" || msbuild != null || mode == "dotnet")
                return new EvaluationHost(directory, mode != "dotnet", msbuild);

            var host = (string)input.Document["toolchain"]?["host"];
            var canUseWorker = OperatingSystem.IsWindows() && File.Exists(WorkerPath);
            if (host == "msbuild" && canUseWorker && Toolset.TryFindVisualStudio() != null)
                return new EvaluationHost(directory, true, null);
            if (!input.Entry.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                return new EvaluationHost(directory, ProjectNeedsDesktop(input.Entry), null);
            if (Toolset.TryRegisterSdk(directory, out var sdkError))
                return new EvaluationHost(directory, SolutionNeedsDesktop(input, targets), null);
            if (canUseWorker)
                return new EvaluationHost(directory, true, null);
            throw new InvalidOperationException(sdkError);
        }

        public static EvaluationHost ForProbe(string[] paths, string mode, string msbuild)
        {
            Validate(mode, msbuild);
            return new EvaluationHost(Path.GetDirectoryName(paths[0]), msbuild != null || mode == "msbuild" ||
                mode == "auto" && paths.Any(path => !CaptureRunner.IsSdkProject(path)), msbuild);
        }

        public static void Validate(string mode, string msbuild)
        {
            if (mode != "auto" && mode != "dotnet" && mode != "msbuild")
                throw new ArgumentException("Use --eval-host auto|msbuild|dotnet.");
            if (mode == "dotnet" && msbuild != null)
                throw new ArgumentException("--eval-host dotnet conflicts with the Visual Studio --msbuild override.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SolutionNeedsDesktop(CaptureInput input, IEnumerable<string> targets)
        {
            var solution = SolutionFile.Parse(input.Entry);
            var selected = targets == null ? Array.Empty<string>() : Toolset.FindTargetsInSolution(solution, input.Root, targets);
            var projects = solution.ProjectsInOrder.Where(p => p.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                selected.Contains(ProjectPaths.Id(input.Root, p.AbsolutePath), StringComparer.Ordinal)).ToArray();
            return CaptureRunner.RelevantProjects(input.Entry, solution, projects).Any(path => !CaptureRunner.IsSdkProject(path));
        }

        private static bool ProjectNeedsDesktop(string entry) =>
            CaptureRunner.ReferencedProjects(new[] { entry }).Any(path => !CaptureRunner.IsSdkProject(path));

        public string[] FindTargets(CaptureInput input, IEnumerable<string> targets)
        {
            if (desktop)
                return RunWorker(new[] { "find-targets", input.Entry, "--root", input.Root }
                    .Concat(targets.SelectMany(target => new[] { "--target", target })))["targets"].ToObject<string[]>();
            Banner = Toolset.RegisterSdk(directory);
            return Toolset.FindTargets(input.Entry, input.Root, targets);
        }

        public InventoryData Read(CaptureInput input)
        {
            if (desktop)
                return InventoryData.FromWorkerDocument((JObject)RunWorker(new[] { "inventory", input.Entry, "--manifest", input.File })["inventory"]);
            Banner = Toolset.RegisterSdk(directory);
            return InventoryReader.Read(input);
        }

        public void Probe(string[] paths)
        {
            if (desktop)
                RunWorker(new[] { "probe" }.Concat(paths), showOutput: true);
            else
            {
                Banner = Toolset.RegisterSdk(directory);
                Console.WriteLine(Banner);
                Toolset.Probe(paths);
            }
        }

        private JObject RunWorker(IEnumerable<string> arguments, bool showOutput = false)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Legacy project evaluation requires Visual Studio MSBuild and the Windows net472-host worker.");
            if (!File.Exists(WorkerPath))
                throw new FileNotFoundException("The Windows x64 evaluation worker is missing. Rebuild or reinstall msbuild-graph with net472-host.", WorkerPath);
            var output = Path.GetTempFileName();
            try
            {
                var start = new ProcessStartInfo(WorkerPath)
                {
                    WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                Toolset.RestoreChildEnvironment(start);
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                start.ArgumentList.Add("--out");
                start.ArgumentList.Add(output);
                if (desktopExecutable != null)
                {
                    start.ArgumentList.Add("--msbuild");
                    start.ArgumentList.Add(desktopExecutable);
                }
                using var process = Process.Start(start);
                var stderr = process.StandardError.ReadToEndAsync();
                var stdout = process.StandardOutput.ReadToEndAsync();
                process.WaitForExit();
                var diagnostics = stderr.GetAwaiter().GetResult();
                var text = stdout.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                    throw new InvalidDataException($"net472-host exited {process.ExitCode}: {diagnostics.TrimEnd()}");
                using var input = new JsonTextReader(File.OpenText(output)) { DateParseHandling = DateParseHandling.None };
                var result = JObject.Load(input);
                Banner = "net472-host · " + (string)result["toolset"];
                var otherDiagnostics = diagnostics.Split('\n').Skip(1).Where(line => !string.IsNullOrWhiteSpace(line));
                foreach (var line in otherDiagnostics) Console.Error.WriteLine(line.TrimEnd());
                if (showOutput)
                {
                    Console.WriteLine(Banner);
                    Console.Write(text);
                }
                return result;
            }
            finally { File.Delete(output); }
        }
    }
}
