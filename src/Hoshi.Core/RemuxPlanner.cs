namespace Hoshi.Core;

/// <summary>mp4 -> mkv rules: remux_plan, video_map_args and verify_remux from hoshi.py.</summary>
public static class RemuxPlanner
{
    public static readonly HashSet<string> Mp4Like = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mov" };

    /// <summary>Text subtitles an mp4 can hold; they are converted to SRT.</summary>
    public static readonly HashSet<string> SubToSrt = new() { "mov_text", "tx3g" };

    /// <summary>Subtitle formats mkv can hold; copied as-is.</summary>
    public static readonly HashSet<string> SubCopyOk = new()
    {
        "subrip", "srt", "ass", "ssa", "dvd_subtitle", "dvdsub", "hdmv_pgs_subtitle", "webvtt", "dvb_subtitle", "text",
    };

    public sealed record Plan(bool Ok, string Reason, List<string> SubCodecs, List<string> Notes, List<int> CoverVideoIndexes)
    {
        public static Plan Fail(string reason) => new(false, reason, new(), new(), new());
    }

    /// <summary>Can this mp4/mov be turned into mkv safely?  Cover art is dropped: mkv would turn it
    /// into a second video track.</summary>
    public static Plan Make(List<StreamEntry>? summary, string filePath, string finalOutput)
    {
        if (summary is null) return Plan.Fail("its streams could not be read (damaged?)");
        if (!string.Equals(finalOutput, filePath, StringComparison.Ordinal) && File.Exists(finalOutput))
            return Plan.Fail($"{Path.GetFileName(finalOutput)} already exists next to it");

        var sub = new List<string>();
        foreach (var st in summary.Where(s => s.Type == "subtitle"))
        {
            if (!SubToSrt.Contains(st.Codec) && !SubCopyOk.Contains(st.Codec))
                return Plan.Fail($"it has a '{st.Codec}' subtitle track that mkv cannot hold");
            sub.Add(st.Codec);
        }

        var notes = new List<string>();
        int converted = sub.Count(c => SubToSrt.Contains(c));
        if (converted > 0) notes.Add($"{converted} subtitle track(s) converted from mov_text to SRT text");
        int dropped = summary.Count(s => s.Type is not ("video" or "audio" or "subtitle" or "attachment"));
        if (dropped > 0) notes.Add($"dropped {dropped} non-media data track(s) (e.g. timecode)");
        var videos = summary.Where(s => s.Type == "video").ToList();
        var cover = new List<int>();
        for (int k = 0; k < videos.Count; k++) if (videos[k].AttachedPic) cover.Add(k);
        if (cover.Count > 0) notes.Add($"dropped {cover.Count} embedded cover-art image(s)");
        return new Plan(true, "", sub, notes, cover);
    }

    /// <summary>-map arguments for the video: every video stream except cover-art images.</summary>
    public static List<string> VideoMapArgs(IEnumerable<int> coverIdx)
    {
        var a = new List<string> { "-map", "0:v?" };
        foreach (var k in coverIdx) { a.Add("-map"); a.Add($"-0:v:{k}"); }
        return a;
    }

    /// <summary>Same number of video, audio and subtitle tracks and the same duration.</summary>
    public static (bool Ok, string Reason) Verify(
        List<StreamEntry>? outSummary, List<StreamEntry>? srcSummary, double? outDuration, double? srcDuration)
    {
        if (outSummary is null || srcSummary is null) return (false, "the new file could not be read back");
        static (int v, int a, int s) Counts(List<StreamEntry> l) => (
            l.Count(x => x.Type == "video" && !x.AttachedPic),
            l.Count(x => x.Type == "audio"),
            l.Count(x => x.Type == "subtitle"));
        var a = Counts(srcSummary); var b = Counts(outSummary);
        if (a != b)
            return (false, $"track counts differ (source v{a.v}/a{a.a}/s{a.s}, new file v{b.v}/a{b.a}/s{b.s})");
        return DurationMatches(outDuration, srcDuration);
    }

    public static (bool Ok, string Reason) DurationMatches(double? outDuration, double? srcDuration)
    {
        if (srcDuration is > 0 && outDuration is > 0
            && Math.Abs(outDuration.Value - srcDuration.Value) > Math.Max(2.0, srcDuration.Value * 0.01))
            return (false, $"duration {outDuration.Value:F0}s does not match the source {srcDuration.Value:F0}s (the source may be damaged)");
        return (true, "");
    }
}
