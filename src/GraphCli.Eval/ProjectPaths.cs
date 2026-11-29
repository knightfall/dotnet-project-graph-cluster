using System;
using System.IO;

namespace GraphCli
{
    public static class ProjectPaths
    {
        public static string Root(string input)
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(input)));
            for (var current = directory; current != null; current = current.Parent)
            {
                var marker = Path.Combine(current.FullName, ".git");
                if (Directory.Exists(marker) || File.Exists(marker)) return current.FullName;
            }
            return directory.FullName;
        }

        public static string Id(string root, string path)
        {
            var prefix = RootPrefix(root);
            var absolute = Path.GetFullPath(Path.Combine(prefix, path.Replace('\\', Path.DirectorySeparatorChar)));
            if (absolute.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return absolute.Substring(prefix.Length).Replace('\\', '/').ToLowerInvariant();

            var relative = new Uri(prefix).MakeRelativeUri(new Uri(absolute));
            if (relative.IsAbsoluteUri || !string.Equals(Path.GetPathRoot(prefix), Path.GetPathRoot(absolute), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"External project '{path}' needs a repository root on the same volume or an explicit source mapping.");
            return "external:" + Uri.UnescapeDataString(relative.ToString()).ToLowerInvariant();
        }

        internal static string RootPrefix(string root) => Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

        internal static bool IsUnderRoot(string root, string path) => path.StartsWith(RootPrefix(root), StringComparison.OrdinalIgnoreCase);
    }
}
