namespace Hoshi.Core;

public static class Scanner
{
    public static List<string> Find(IEnumerable<string> roots, ISet<string> extensions)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var found = new HashSet<string>(cmp);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        // A root is a folder to scan, or a single picked file.
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            IEnumerable<string> candidates = File.Exists(root) ? new[] { root }
                : Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", opts) : Array.Empty<string>();
            foreach (var f in candidates)
            {
                if (!extensions.Contains(Path.GetExtension(f))) continue;
                var stem = Path.GetFileNameWithoutExtension(f);
                if (stem.EndsWith("_tmp_stereo", StringComparison.Ordinal)) continue;   // leftovers from an interrupted run
                if (stem.EndsWith("_SAMPLE", StringComparison.Ordinal)) continue;       // comparison clips
                found.Add(Path.GetFullPath(f));
            }
        }
        return found.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }
}
