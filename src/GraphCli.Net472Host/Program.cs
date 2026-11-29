using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json.Linq;

namespace GraphCli
{
    internal static class WorkerProgram
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                var end = args.Length;
                string msbuild = null;
                if (end >= 2 && args[end - 2] == "--msbuild")
                {
                    msbuild = args[end - 1];
                    end -= 2;
                }
                if (end < 3 || args[end - 2] != "--out") throw new ArgumentException("Worker requires a command and --out <file>.");
                var toolset = Toolset.RegisterDesktop(msbuild);
                Console.Error.WriteLine(toolset);
                var result = Execute(args.Take(end - 2).ToArray());
                result["toolset"] = toolset;
                File.WriteAllText(args[end - 1], result.ToString());
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static JObject Execute(string[] args)
        {
            switch (args[0])
            {
                case "inventory" when args.Length == 4 && args[2] == "--manifest":
                    return new JObject { ["inventory"] = InventoryReader.Read(CaptureInput.Open(args[1], args[3])).ToWorkerDocument() };
                case "find-targets" when args.Length >= 6 && args[2] == "--root" && (args.Length - 4) % 2 == 0:
                    var options = args.Skip(4).Where((_, index) => index % 2 == 0);
                    if (options.Any(option => option != "--target")) throw new ArgumentException("Expected one or more --target options.");
                    var targets = args.Skip(5).Where((_, index) => index % 2 == 0);
                    return new JObject { ["targets"] = new JArray(Toolset.FindTargets(args[1], args[3], targets)) };
                case "probe" when args.Length >= 2:
                    Toolset.Probe(args.Skip(1).ToArray());
                    return new JObject();
                default:
                    throw new ArgumentException("Unknown or incomplete evaluation worker command.");
            }
        }
    }
}
