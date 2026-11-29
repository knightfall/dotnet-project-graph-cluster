using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Build.Execution;

namespace GraphCli
{
    internal static class ProjectSignals
    {
        private static readonly HashSet<string> TestDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "xunit", "xunit.core", "xunit.assert", "nunit", "nunit.framework", "MSTest.TestFramework",
            "Microsoft.VisualStudio.TestTools.UnitTesting", "Microsoft.VisualStudio.TestPlatform.TestFramework",
            "Microsoft.VisualStudio.QualityTools.UnitTestFramework", "Microsoft.NET.Test.Sdk"
        };

        public static void Collect(ProjectInstance project, Evaluation ev, Func<string,string> label)
        {
            var projectPath = label(project.FullPath);
            var directory = Path.GetDirectoryName(project.FullPath);
            Action<string,string,string> add = (kind, value, source) =>
                ev.Signals.Add(new Signal { Kind = kind, Value = value, Source = source });
            foreach (var name in new[] { "IsTestProject", "GraphTestSupport", "UseWPF", "UseWindowsForms" })
            {
                var value = project.GetPropertyValue(name);
                if (!string.IsNullOrEmpty(value)) add(name, value, projectPath + "#" + name);
            }
            foreach (var guid in project.GetPropertyValue("ProjectTypeGuids").Split(';').Select(s => s.Trim()))
            {
                if (string.Equals(guid, "{3AC096D0-A1C2-E12C-1390-A8335801FDAB}", StringComparison.OrdinalIgnoreCase))
                    add("testGuid", guid, projectPath);
                if (string.Equals(guid, "{349C5851-65DF-11DA-9384-00065B846F21}", StringComparison.OrdinalIgnoreCase))
                    add("classicWeb", guid, projectPath);
            }
            foreach (var reference in ev.References)
            {
                var name = reference.Include.Split(',')[0].Trim();
                if ((reference.Kind == "Reference" || reference.Kind == "PackageReference") && TestDependencies.Contains(name))
                    add("testDependency", name, reference.Source);
                if (reference.Kind == "COMReference") add("interop", name, reference.Source);
                if (reference.Kind == "NativeReference") add("nativeDependency", name, reference.Source);
                if (reference.Kind != "Reference") continue;
                if (new[] { "System.Web", "System.Windows.Forms", "PresentationFramework", "System.ServiceModel" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                    add("runtimeReference", name, reference.Source);
            }
            foreach (var path in project.ImportPaths.Where(p => string.Equals(Path.GetFileName(p), "Microsoft.WebApplication.targets", StringComparison.OrdinalIgnoreCase)))
                add("classicWeb", "WebApplication targets", label(path));

            var config = Path.Combine(directory, "packages.config");
            ev.PackageFormat = File.Exists(config) ? "packages.config" :
                ev.References.Any(r => r.Kind == "PackageReference") ? "PackageReference" : "none";
            if (File.Exists(config))
            {
                add("packagesConfig", "packages.config", label(config));
                foreach (var package in XDocument.Load(config).Descendants("package"))
                {
                    var id = (string)package.Attribute("id");
                    var version = (string)package.Attribute("version");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version)) continue;
                    if (TestDependencies.Contains(id)) add("testDependency", id, label(config));
                    var solutionDir = project.GetPropertyValue("SolutionDir");
                    var packageRoot = string.IsNullOrEmpty(solutionDir) ? null : Path.Combine(solutionDir, "packages", id + "." + version);
                    if (packageRoot == null || !Directory.Exists(packageRoot))
                    {
                        add("packageContentsUnknown", id + "/" + version, label(config));
                        continue;
                    }
                    foreach (var file in Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories))
                    {
                        var relative = file.Substring(packageRoot.Length + 1);
                        if (relative.StartsWith(@"content\", StringComparison.OrdinalIgnoreCase) ||
                            relative.EndsWith(".transform", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(relative, @"tools\install.ps1", StringComparison.OrdinalIgnoreCase))
                            add("packageInstallContent", id + "/" + relative.Replace('\\','/'), label(config));
                    }
                }
            }
            foreach (var item in project.GetItems("Content").Concat(project.GetItems("None")))
            {
                var file = item.GetMetadataValue("FullPath");
                if (file.EndsWith(".svc", StringComparison.OrdinalIgnoreCase) && File.Exists(file) &&
                    File.ReadAllText(file).IndexOf("ServiceHost", StringComparison.OrdinalIgnoreCase) >= 0)
                    add("wcfHosting", "svc directive", label(file));
                if (file.EndsWith(".config", StringComparison.OrdinalIgnoreCase) && File.Exists(file) &&
                    (Path.GetFileName(file).Equals("web.config", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals("app.config", StringComparison.OrdinalIgnoreCase)))
                {
                    var services = XDocument.Load(file).Root?.Element("system.serviceModel")?.Element("services");
                    foreach (var service in services?.Elements("service") ?? Enumerable.Empty<XElement>())
                        if (service.Attribute("name") != null) add("wcfHosting", (string)service.Attribute("name"), label(file));
                }
            }
            ev.Signals = ev.Signals.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.Value, StringComparer.Ordinal)
                .ThenBy(s => s.Source, StringComparer.Ordinal).ToList();
        }
    }
}
