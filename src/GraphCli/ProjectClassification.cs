using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GraphCli
{
    internal static class ProjectClassification
    {
        private static readonly HashSet<string> GenericFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "src", "tests", "test", "modules", "features", "shared", "common", "tools",
            "libraries", "lib", "projects", "clients", "consumers", "fixtures", "host"
        };

        public static string Module(InventoryProject project)
        {
            var folder = (project.SolutionFolder ?? "").Split('/').LastOrDefault(p => p.Length > 0 && !GenericFolders.Contains(p));
            if (folder != null) return folder.ToLowerInvariant();

            var segments = project.Id.Split('/');
            for (var i = 0; i + 2 < segments.Length; i++)
                if ((segments[i] == "modules" || segments[i] == "features") && !GenericFolders.Contains(segments[i + 1]))
                    return segments[i + 1];
            return null;
        }

        public static string Role(InventoryProject project)
        {
            var signals = project.Evaluations.SelectMany(e => e.Signals);
            var explicitFalse = signals.Any(s => s.Kind == "IsTestProject" && Is(s.Value, "false"));
            var test = signals.Any(s => s.Kind == "testDependency" || s.Kind == "testGuid" ||
                s.Kind == "IsTestProject" && Is(s.Value, "true"));
            var support = signals.Any(s => s.Kind == "GraphTestSupport" && Is(s.Value, "true"));
            if (test && (explicitFalse || support)) return "uncertain";
            if (test) return "test";
            if (support) return "support";
            return "production";
        }

        public static string Risk(Signal signal, string phase)
        {
            if (phase == "format")
            {
                if (signal.Kind == "classicWeb" || signal.Kind == "packagesConfig" ||
                    signal.Kind == "packageInstallContent" || signal.Kind == "packageContentsUnknown")
                    return signal.Kind;
                return null;
            }
            if (signal.Kind == "runtimeReference") return signal.Value;
            if (signal.Kind == "wcfHosting" || signal.Kind == "interop" || signal.Kind == "nativeDependency")
                return signal.Kind;
            return (signal.Kind == "UseWPF" || signal.Kind == "UseWindowsForms") && Is(signal.Value, "true")
                ? signal.Kind : null;
        }

        private static bool Is(string value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
    }
}
