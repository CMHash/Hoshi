using System.Globalization;

namespace Hoshi.Core;

/// <summary>One audio stream of a file. Generated = created by Hoshi (or the Python script) earlier.</summary>
public sealed record AudioStream(int Index, int Channels, string? Language, string Title, bool Generated, bool IsDefault = false)
{
    // Mutable copy helper used by the mp4 layout fallback.
    public AudioStream AsGenerated() => this with { Generated = true };
}

public sealed record AudioInfo(IReadOnlyList<AudioStream> Streams, string? Marker, string? Build = null);

/// <summary>Any stream of a file (used by the mp4 -> mkv remux planner).</summary>
public sealed record StreamEntry(int Index, string Type, string Codec, bool AttachedPic);

/// <summary>MkvPropEdit is optional: when set, default/forced flags of .mkv files are edited in place with it
/// (about a second per file, no copy). Without it Hoshi copies the file with ffmpeg instead.</summary>
public sealed record ToolPaths(string Ffmpeg, string Ffprobe, string? MkvPropEdit = null);

public enum FileStatus
{
    Converted, Remuxed, AlreadyStereo, Skipped, WouldConvert, WouldRemux, NotRemuxed, Error, Cancelled,
    /// <summary>Only the default / forced flags of existing tracks were corrected (no audio was rebuilt).</summary>
    FlagsFixed,
    WouldFixFlags,
}

public sealed record FileResult(string Path, FileStatus Status, string? Message = null, string? FinalPath = null);

public sealed record FfProgress(double Percent, long BytesWritten, double MbPerSec);

/// <summary>Everything a run needs to know. Defaults match hoshi.py.</summary>
public sealed class HoshiOptions
{
    public string Profile { get; set; } = Profiles.DefaultName;
    public double DuckDepthDb { get; set; } = Profiles.DefaultDuckDepth;
    /// <summary>Build the 2.1 (AC-3) track as well as the 2.0 track.</summary>
    public bool Keep21Track { get; set; } = true;
    /// <summary>Which audio track plays by default in files that hold Hoshi's tracks.</summary>
    public DefaultAudioChoice DefaultAudio { get; set; } = DefaultAudioChoice.Stereo;
    /// <summary>Clear the "default" flag on subtitle tracks so subtitles do not switch on by themselves.
    /// The tracks stay in the file and can still be chosen by hand.</summary>
    public bool ClearDefaultSubtitles { get; set; }
    /// <summary>Only with ClearDefaultSubtitles: also clear forced subtitle tracks (default AND forced flags).</summary>
    public bool ClearForcedSubtitles { get; set; }
    /// <summary>Keep the original file and write a separate "_stereo" copy instead.</summary>
    public bool KeepOriginalFile { get; set; }
    /// <summary>.mp4/.m4v/.mov files always end up as .mkv.</summary>
    public bool RemuxToMkv { get; set; } = true;
    public bool DryRun { get; set; }
    /// <summary>Rebuild the generated tracks on files that were already processed.</summary>
    public bool Redo { get; set; }
    /// <summary>Forced redo: also rebuild up-to-date files that were built before this moment.</summary>
    public DateTime? RebuildBefore { get; set; }
    public int Workers { get; set; } = 1;
    public string Language { get; set; } = "eng";
    public HashSet<string> Extensions { get; set; } = new(DefaultExtensions, StringComparer.OrdinalIgnoreCase);
    /// <summary>Extra free space (bytes) that must remain beyond the temporary copy.</summary>
    public long FreeSpaceHeadroomBytes { get; set; } = 1L * 1024 * 1024 * 1024;

    public static readonly string[] DefaultExtensions =
        { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv" };

    public static DefaultAudioChoice ParseDefaultAudio(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "stereo21" or "2.1" or "21" => DefaultAudioChoice.Stereo21,
        "original" => DefaultAudioChoice.Original,
        _ => DefaultAudioChoice.Stereo,
    };

    public static HashSet<string> ParseExtensions(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (csv ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var e = raw.Trim().TrimStart('.').ToLowerInvariant();
            if (e.Length > 0) set.Add("." + e);
        }
        return set.Count == 0 ? new HashSet<string>(DefaultExtensions, StringComparer.OrdinalIgnoreCase) : set;
    }
}

internal static class Fmt
{
    /// <summary>Invariant number text for ffmpeg expressions (never a decimal comma).</summary>
    public static string N(double d) => d.ToString("0.##########", CultureInfo.InvariantCulture);
    public static string F4(double d) => d.ToString("F4", CultureInfo.InvariantCulture);
    public static string LayoutName(int channels) => channels switch { 6 => "5.1", 8 => "7.1", _ => $"{channels}ch" };
}
