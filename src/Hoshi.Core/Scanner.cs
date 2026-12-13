namespace Hoshi.Core;

public static class Scanner
{
    public static List<string> Find(IEnumerable<string> roots, ISet<string> extensions)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var found = new HashSet<string>(cmp);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", opts))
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
