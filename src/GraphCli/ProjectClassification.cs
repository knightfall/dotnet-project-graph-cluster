using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GraphCli
{
    internal static class ProjectClassification
    {
        private static readonly HashSet<string> GenericTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "src", "source", "tests", "test", "unit", "integration", "functional", "acceptance",
            "specs", "spec", "modules", "module", "features", "feature", "shared", "common",
            "tools", "tool", "libraries", "library", "lib", "libs", "projects", "project",
            "support", "clients", "client", "consumers", "fixtures", "host", "themes", "theme",
            "plugins", "plugin", "providers", "provider", "extensions", "extension", "skins", "skin",
            "admin", "deprecated", "legacy", "obsolete", "archive", "archived", "old", "retired",
            "samples", "sample", "examples", "example", "benchmarks", "benchmark"
        };

        private static readonly HashSet<string> UmbrellaTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "platform", "solution"
        };

        private static readonly HashSet<string> ContainerSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "modules", "features", "providers", "plugins", "extensions"
        };

        private static readonly char[] TokenSeparators = { '.', '-', '_', ' ' };

        public static string Module(InventoryProject project)
        {
            var folders = (project.SolutionFolder ?? "").Split('/')
                .Where(segment => segment.Length > 0).ToArray();
            if (folders.Length > 0 && IsSpecificFeatureSegment(folders[folders.Length - 1]))
                return folders[folders.Length - 1].ToLowerInvariant();

            var segments = project.Id.Split('/');
            for (var i = 0; i + 2 < segments.Length; i++)
            {
                if (!IsContainerPathSegment(segments[i])) continue;
                var candidate = i + 1;
                while (candidate + 1 < segments.Length && !IsSpecificFeatureSegment(segments[candidate]))
                    candidate++;
                if (candidate + 1 < segments.Length)
                    return segments[candidate];
            }

            for (var i = folders.Length - 2; i >= 0; i--)
                if (IsSpecificFeatureSegment(folders[i]))
                    return folders[i].ToLowerInvariant();
            return null;
        }

        public static Dictionary<string, string> ResolveModules(IEnumerable<InventoryProject> projects,
            Dictionary<string, string> roles)
        {
            var list = projects.ToList();
            var resolved = list.ToDictionary(p => p.Id, Module, StringComparer.Ordinal);
            var parentModules = new HashSet<string>(
                list.Where(p => roles.TryGetValue(p.Id, out var role) && role == "production")
                    .Select(p => resolved[p.Id])
                    .Where(IsFoldableParentModule),
                StringComparer.Ordinal);

            foreach (var project in list)
            {
                var module = resolved[project.Id];
                if (module == null) continue;
                var parts = module.Split('.');
                for (var length = 2; length < parts.Length; length++)
                {
                    var prefix = string.Join(".", parts, 0, length);
                    if (parentModules.Contains(prefix))
                    {
                        resolved[project.Id] = prefix;
                        break;
                    }
                }
            }
            return resolved;
        }

        private static bool IsSpecificFeatureSegment(string segment)
        {
            var tokens = segment.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 0 &&
                !tokens.All(GenericTokens.Contains) &&
                !tokens.Any(UmbrellaTokens.Contains);
        }

        private static bool IsContainerPathSegment(string segment)
        {
            var tokens = segment.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 0 &&
                ContainerSegments.Contains(tokens[tokens.Length - 1]) &&
                tokens.All(GenericTokens.Contains);
        }

        private static bool IsFoldableParentModule(string module)
        {
            if (string.IsNullOrEmpty(module)) return false;
            var parts = module.Split('.');
            return parts.Length >= 2 && !GenericTokens.Contains(parts[parts.Length - 1]);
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
