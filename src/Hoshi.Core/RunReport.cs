namespace Hoshi.Core;

public sealed class PathReason
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class CountRow
{
    public int Count { get; set; }
    public string Label { get; set; } = "";
    public string Color { get; set; } = "";
}

/// <summary>Everything the end-of-run readout needs. Mirrors NOT_REMUXED / REMUX_NOTES / RENAMED and the counters in hoshi.py.</summary>
public sealed class RunReport
{
    private readonly object _l = new();
    private readonly Dictionary<FileStatus, int> _counts = new();
    private readonly List<PathReason> _notRemuxed = new();
    private readonly List<PathReason> _notes = new();
    private int _renamed;

    public void NotRemuxed(string path, string reason) { lock (_l) _notRemuxed.Add(new PathReason { Path = path, Reason = reason }); }
    public void Note(string path, string note) { lock (_l) _notes.Add(new PathReason { Path = path, Reason = note }); }
    public void Renamed() { lock (_l) _renamed++; }
    public void Count(FileStatus s) { lock (_l) _counts[s] = _counts.GetValueOrDefault(s) + 1; }

    public int CountOf(FileStatus s) { lock (_l) return _counts.GetValueOrDefault(s); }
    public List<PathReason> NotRemuxedList() { lock (_l) return _notRemuxed.OrderBy(x => x.Path, StringComparer.Ordinal).ToList(); }
    public List<PathReason> NotesList() { lock (_l) return _notes.OrderBy(x => x.Path, StringComparer.Ordinal).ToList(); }
    public int RenamedCount() { lock (_l) return _renamed; }
}

/// <summary>The finished run: "HOSHI'S LOG".</summary>
public sealed class RunSummary
{
    public string Stardate { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime FinishedUtc { get; set; }
    public int Scanned { get; set; }
    public double TookSeconds { get; set; }
    public bool DryRun { get; set; }
    public bool Cancelled { get; set; }
    public string Profile { get; set; } = "";
    public string Trigger { get; set; } = "";
    public List<CountRow> Rows { get; set; } = new();
    public List<PathReason> NotRemuxed { get; set; } = new();
    public List<PathReason> RemuxNotes { get; set; } = new();
    public int RenamedCount { get; set; }
    public int Attention { get; set; }
    public int Errors { get; set; }
    /// <summary>Files actually modified (converted or remuxed).</summary>
    public int ChangedCount { get; set; }
    /// <summary>Extra sentences added by the host (for example: the library rescan was queued).</summary>
    public string? HostNote { get; set; }
    /// <summary>The log entry as plain sentences (also written to Jellyfin's log).</summary>
    public List<string> Lines { get; set; } = new();
    public string Bottom { get; set; } = "";

    public static string Took(double seconds)
    {
        int secs = (int)seconds; int hrs = secs / 3600; int mins = secs % 3600 / 60; int sec = secs % 60;
        return hrs > 0 ? $"{hrs}h {mins:D2}m {sec:D2}s" : mins > 0 ? $"{mins}m {sec:D2}s" : $"{sec}s";
    }

    public static RunSummary Build(RunReport r, int scanned, DateTime startedUtc, bool dryRun, bool cancelled, string profile, string trigger)
    {
        var s = new RunSummary
        {
            Stardate = Core.Stardate.Now(), StartedUtc = startedUtc, FinishedUtc = DateTime.UtcNow,
            Scanned = scanned, DryRun = dryRun, Cancelled = cancelled, Profile = profile, Trigger = trigger,
        };
        s.TookSeconds = (s.FinishedUtc - startedUtc).TotalSeconds;
        s.NotRemuxed = r.NotRemuxedList();
        s.RemuxNotes = r.NotesList();
        s.RenamedCount = r.RenamedCount();
        s.Errors = r.CountOf(FileStatus.Error);
        s.ChangedCount = r.CountOf(FileStatus.Converted) + r.CountOf(FileStatus.Remuxed) + r.CountOf(FileStatus.FlagsFixed);
        s.Attention = s.Errors + r.CountOf(FileStatus.NotRemuxed);

        var lines = s.Lines;
        lines.Add($"Scanned {scanned} file(s) in {Took(s.TookSeconds)}.");
        if (cancelled) lines.Add("Run cancelled. Unfinished files were left untouched.");
        if (dryRun) lines.Add("Simulation complete. No files were changed.");
        else
        {
            var done = new List<string>();
            if (r.CountOf(FileStatus.Converted) > 0) done.Add($"added new audio to {r.CountOf(FileStatus.Converted)}");
            if (r.CountOf(FileStatus.Remuxed) > 0) done.Add($"remuxed {r.CountOf(FileStatus.Remuxed)} to mkv");
            if (r.CountOf(FileStatus.FlagsFixed) > 0) done.Add($"corrected default tracks on {r.CountOf(FileStatus.FlagsFixed)}");
            if (done.Count > 0)
            {
                var sentence = string.Join(", ", done);
                lines.Add(char.ToUpperInvariant(sentence[0]) + sentence[1..] + ".");
            }
        }
        if (s.Attention > 0) lines.Add($"{s.Attention} file(s) need attention.");

        void Row(FileStatus st, string color, string label)
        {
            int n = r.CountOf(st);
            if (n > 0) s.Rows.Add(new CountRow { Count = n, Label = label, Color = color });
        }
        Row(FileStatus.Converted, "gold", "Files processed (new audio added, original kept)");
        Row(FileStatus.Remuxed, "orange", "Remuxed to mkv (no audio change needed)");
        Row(FileStatus.FlagsFixed, "orange", "Default audio / subtitles corrected (nothing re-encoded)");
        Row(FileStatus.WouldConvert, "violet", "Would process (simulation)");
        Row(FileStatus.WouldRemux, "violet", "Would remux to mkv (simulation)");
        Row(FileStatus.WouldFixFlags, "violet", "Would correct default audio / subtitles (simulation)");
        Row(FileStatus.AlreadyStereo, "periwinkle", "Already nominal");
        Row(FileStatus.Skipped, "gold", "No signal (skipped)");
        Row(FileStatus.NotRemuxed, "gold", "Not remuxed (left untouched, see yellow alert)");
        Row(FileStatus.Error, "alert", "Red alerts (originals untouched)");
        Row(FileStatus.Cancelled, "gold", "Cancelled (originals untouched)");
        foreach (var row in s.Rows) lines.Add($"{row.Count,3}  {row.Label}");
        if (s.RenamedCount > 0 && !dryRun) lines.Add("Filenames changed to .mkv: Radarr/Sonarr need a rescan.");
        s.Bottom = dryRun ? "SIMULATION: NO CHANGES MADE" : "ALL ORIGINAL AUDIO PRESERVED";
        return s;
    }
}
