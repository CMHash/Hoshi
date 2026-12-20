namespace Hoshi.Core;

/// <summary>Which audio track should play by default. Only used for files that hold Hoshi's generated tracks.</summary>
public enum DefaultAudioChoice
{
    /// <summary>The generated Stereo 2.0 track (the behaviour of every earlier version).</summary>
    Stereo,
    /// <summary>The generated 2.1 track; falls back to the 2.0 when the file has no 2.1.</summary>
    Stereo21,
    /// <summary>The first original track (5.1 / 7.1 ...).</summary>
    Original,
}

/// <summary>A subtitle track as far as the default / forced flags are concerned. Ordinal = position among subtitle tracks (0-based).</summary>
public sealed record SubtitleStream(int Ordinal, bool Default, bool Forced);

/// <summary>One flag on one track. Kind is 'a' (audio) or 's' (subtitle); Ordinal is the 0-based position among tracks
/// of that kind; Flag is "default" or "forced"; Value is the wanted state.</summary>
public sealed record FlagChange(char Kind, int Ordinal, string Flag, bool Value);

/// <summary>The flag corrections a file needs. Empty = the file already matches the settings.</summary>
public sealed class FlagPlan
{
    public List<FlagChange> Changes { get; } = new();
    public bool IsEmpty => Changes.Count == 0;
    public IEnumerable<FlagChange> Subtitles => Changes.Where(c => c.Kind == 's');
    public bool HasSubtitleChanges => Changes.Any(c => c.Kind == 's');
    public int SubtitleTracks => Changes.Where(c => c.Kind == 's').Select(c => c.Ordinal).Distinct().Count();
    public bool HasAudioChanges => Changes.Any(c => c.Kind == 'a');

    /// <summary>The audio ordinal that should be the only default, when the plan covers audio.</summary>
    public int? AudioDefault { get; set; }
    /// <summary>Plain-language summary for the log ("default audio: original 5.1, clear default on 2 subtitle track(s)").</summary>
    public string Text { get; set; } = "";
}

public static class FlagPlanner
{
    /// <summary>Position (among the output audio tracks of a fresh mix) of the track that should be default:
    /// new 2.0 first, then the optional 2.1, then the originals.</summary>
    public static int DefaultOutputIndex(DefaultAudioChoice choice, bool want21) => choice switch
    {
        DefaultAudioChoice.Stereo21 => want21 ? 1 : 0,
        DefaultAudioChoice.Original => want21 ? 2 : 1,
        _ => 0,
    };

    /// <summary>Which of the file's existing audio tracks should be the default, or null when the file has none to pick
    /// (for example no generated 2.0). Position = audio ordinal.</summary>
    public static int? ChooseDefaultAudio(IReadOnlyList<AudioStream> audio, DefaultAudioChoice choice)
    {
        int Find(Func<AudioStream, bool> f) { for (int i = 0; i < audio.Count; i++) if (f(audio[i])) return i; return -1; }
        int s20 = Find(a => a.Generated && a.Channels == 2);
        int s21 = Find(a => a.Generated && a.Channels == 3);
        int orig = Find(a => !a.Generated);
        int pick = choice switch
        {
            DefaultAudioChoice.Stereo21 => s21 >= 0 ? s21 : s20,
            DefaultAudioChoice.Original => orig,
            _ => s20,
        };
        return pick >= 0 ? pick : null;
    }

    /// <summary>What has to change in a file so that it matches the settings.
    /// Audio: only for files that hold Hoshi's tracks; exactly one track is default afterwards.
    /// Subtitles: when ClearDefaultSubtitles is on, tracks with the default flag lose it; forced tracks are left alone
    /// unless ClearForcedSubtitles is on too (then they lose both flags).</summary>
    public static FlagPlan Plan(IReadOnlyList<AudioStream> audio, IReadOnlyList<SubtitleStream> subs, HoshiOptions o)
    {
        var plan = new FlagPlan();
        var parts = new List<string>();

        if (audio.Any(a => a.Generated) && ChooseDefaultAudio(audio, o.DefaultAudio) is int pick)
        {
            plan.AudioDefault = pick;
            for (int i = 0; i < audio.Count; i++)
            {
                bool want = i == pick;
                if (audio[i].IsDefault != want) plan.Changes.Add(new FlagChange('a', i, "default", want));
            }
            if (plan.HasAudioChanges)
            {
                var a = audio[pick];
                string name = !a.Generated ? $"original {Fmt.LayoutName(a.Channels)}" : a.Channels == 2 ? "Stereo 2.0" : "2.1";
                parts.Add($"default audio: {name}");
            }
        }

        if (o.ClearDefaultSubtitles)
        {
            foreach (var s in subs)
            {
                if (s.Default && (!s.Forced || o.ClearForcedSubtitles))
                    plan.Changes.Add(new FlagChange('s', s.Ordinal, "default", false));
                if (o.ClearForcedSubtitles && s.Forced)
                    plan.Changes.Add(new FlagChange('s', s.Ordinal, "forced", false));
            }
            if (plan.HasSubtitleChanges) parts.Add($"subtitles off by default on {plan.SubtitleTracks} track(s)");
        }

        plan.Text = string.Join(", ", parts);
        return plan;
    }
}

/// <summary>Helpers for editing default / forced flags: finding mkvpropedit and building its arguments.</summary>
public static class FlagTools
{
    /// <summary>The configured path when it exists, otherwise mkvpropedit on PATH or in the usual install folders; null if not found.</summary>
    public static string? FindMkvPropEdit(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var c = configured.Trim();
            if (File.Exists(c)) return c;
        }
        string exe = OperatingSystem.IsWindows() ? "mkvpropedit.exe" : "mkvpropedit";
        var dirs = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (OperatingSystem.IsWindows())
        {
            foreach (var env in new[] { "ProgramFiles", "ProgramFiles(x86)" })
            {
                var pf = Environment.GetEnvironmentVariable(env);
                if (!string.IsNullOrEmpty(pf)) dirs.Add(Path.Combine(pf, "MKVToolNix"));
            }
        }
        else
        {
            dirs.AddRange(new[] { "/usr/bin", "/usr/local/bin", "/opt/homebrew/bin", "/snap/bin" });
        }
        foreach (var d in dirs)
        {
            try
            {
                var p = Path.Combine(d.Trim('"'), exe);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* a malformed PATH entry */ }
        }
        return null;
    }

    /// <summary>mkvpropedit can edit Matroska / WebM files in place.</summary>
    public static bool IsMatroska(string path) =>
        Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase);

    /// <summary>"file --edit track:a2 --set flag-default=1 --edit track:s1 --set flag-default=0 ..." (mkvpropedit counts tracks of a kind from 1).</summary>
    public static List<string> MkvPropEditArgs(string path, FlagPlan plan)
    {
        var a = new List<string> { path };
        foreach (var g in plan.Changes.GroupBy(c => (c.Kind, c.Ordinal)).OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Ordinal))
        {
            a.Add("--edit");
            a.Add($"track:{g.Key.Kind}{g.Key.Ordinal + 1}");
            foreach (var c in g) { a.Add("--set"); a.Add($"flag-{c.Flag}={(c.Value ? 1 : 0)}"); }
        }
        return a;
    }
}
