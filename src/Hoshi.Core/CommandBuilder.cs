namespace Hoshi.Core;

/// <summary>Builds ffmpeg argument lists (build_cmd, build_remux_cmd, make_sample in hoshi.py).
/// Arguments are passed as a list, never as one shell string, so paths need no quoting.</summary>
public static class CommandBuilder
{
    private static readonly string[] Prefix = { "-y", "-nostdin" };

    private static string TitleFor(AudioStream a, string label) =>
        a.Channels == 2 ? $"Stereo 2.0 - {label}" : $"2.1 - {label} + bass";

    /// <summary>[new 2.0] [new 2.1 if want21] [every original audio track] + video, subtitles,
    /// chapters, attachments. Originals are stream-copied. Caller appends "-progress ... output".</summary>
    public static List<string> BuildMix(
        string input, string outPath, IReadOnlyList<AudioStream> originals, MixProfile profile,
        double duckDepth, string? language, bool want21,
        IReadOnlyList<string>? subCodecs = null, IReadOnlyList<int>? coverV = null,
        DefaultAudioChoice defaultAudio = DefaultAudioChoice.Stereo, FlagPlan? flags = null)
    {
        var src = originals[0];                  // the main track the new mixes are built from
        var gr = FilterGraph.Build(profile, $"[0:{src.Index}]", src.Channels, "", duckDepth, want21);
        string label = profile.Label;
        string? lang = src.Language ?? (string.IsNullOrEmpty(language) ? null : language);
        int nGen = want21 ? 2 : 1;

        var cmd = new List<string>(Prefix) { "-i", input, "-filter_complex", gr.Graph };
        cmd.AddRange(RemuxPlanner.VideoMapArgs(coverV ?? Array.Empty<int>()));
        cmd.AddRange(new[] { "-map", gr.Out20 });
        if (want21) cmd.AddRange(new[] { "-map", gr.Out21! });
        foreach (var s in originals) cmd.AddRange(new[] { "-map", $"0:{s.Index}" });
        cmd.AddRange(new[] { "-map", "0:s?" });
        bool outMkv = outPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
        if (outMkv) cmd.AddRange(new[] { "-map", "0:t?" });          // attachments such as subtitle fonts
        cmd.AddRange(new[] { "-c:v", "copy", "-c:s", "copy", "-c:a", "copy",
                             "-c:a:0", "aac", "-b:a:0", Profiles.AacBitrate, "-ar:a:0", Profiles.OutputRate });
        if (want21)
            cmd.AddRange(new[] { "-c:a:1", "ac3", "-b:a:1", Profiles.Ac3Bitrate, "-ar:a:1", Profiles.OutputRate });
        for (int j = 0; j < (subCodecs?.Count ?? 0); j++)               // mp4 text subtitles -> SRT for mkv
            if (RemuxPlanner.SubToSrt.Contains(subCodecs![j])) cmd.AddRange(new[] { $"-c:s:{j}", "srt" });

        var titles = want21
            ? new[] { $"Stereo 2.0 - {label}", $"2.1 - {label} + bass" }
            : new[] { $"Stereo 2.0 - {label}" };
        for (int i = 0; i < titles.Length; i++)
        {
            cmd.AddRange(new[] { $"-metadata:s:a:{i}", $"title={titles[i]}", $"-metadata:s:a:{i}", $"{MediaProbe.GenTag}=1" });
            if (lang != null) cmd.AddRange(new[] { $"-metadata:s:a:{i}", $"language={lang}" });
        }
        // Give untitled original tracks a readable name (e.g. "Original 5.1"); titled ones are left alone.
        for (int k = 0; k < originals.Count; k++)
            if (string.IsNullOrEmpty(originals[k].Title))
                cmd.AddRange(new[] { $"-metadata:s:a:{k + nGen}", $"title=Original {Fmt.LayoutName(originals[k].Channels)}" });

        int chosen = FlagPlanner.DefaultOutputIndex(defaultAudio, want21);   // 0 = the new 2.0 (the usual choice)
        for (int k = 0; k < originals.Count + nGen; k++)                     // exactly one track claims default
            cmd.AddRange(new[] { $"-disposition:a:{k}", k == chosen ? "default" : "0" });
        if (flags != null && flags.HasSubtitleChanges)                       // subtitles that must not switch on by themselves
        {
            AddFlagArgs(cmd, flags.Subtitles);
            if (outMkv) cmd.AddRange(new[] { "-default_mode", "passthrough" });   // do not let the mkv muxer re-mark one
        }
        cmd.AddRange(new[] { "-metadata", $"{MediaProbe.MarkerTag}={profile.Name}" });
        var stamp = new BuildStamp(BuildStamp.CurrentVersion, profile.Name, duckDepth, want21, DateTime.UtcNow);
        cmd.AddRange(new[] { "-metadata", $"{BuildStamp.Tag}={stamp}" });
        if (RemuxPlanner.Mp4Like.Contains(Path.GetExtension(outPath)))
            cmd.AddRange(new[] { "-movflags", "+use_metadata_tags" });  // lets mp4 keep custom tags
        return cmd;
    }

    /// <summary>A pure container change to mkv: everything stream-copied. Untitled original surround
    /// tracks get an "Original 5.1" title, and tracks generated earlier get their tag and title back.</summary>
    public static List<string> BuildRemux(
        string input, IReadOnlyList<AudioStream> audio, string? marker,
        IReadOnlyList<string> subCodecs, IReadOnlyList<int> coverV, FlagPlan? flags = null)
    {
        var cmd = new List<string>(Prefix) { "-i", input };
        cmd.AddRange(RemuxPlanner.VideoMapArgs(coverV));
        cmd.AddRange(new[] { "-map", "0:a?", "-map", "0:s?", "-map_chapters", "0", "-c", "copy" });
        for (int j = 0; j < subCodecs.Count; j++)
            if (RemuxPlanner.SubToSrt.Contains(subCodecs[j])) cmd.AddRange(new[] { $"-c:s:{j}", "srt" });

        string label = !string.IsNullOrEmpty(marker) && Profiles.Exists(marker) ? Profiles.Get(marker).Label : "converted";
        for (int k = 0; k < audio.Count; k++)
        {
            var a = audio[k];
            if (a.Generated)
            {
                string title = string.IsNullOrEmpty(a.Title) ? TitleFor(a, label) : a.Title;
                cmd.AddRange(new[] { $"-metadata:s:a:{k}", $"title={title}", $"-metadata:s:a:{k}", $"{MediaProbe.GenTag}=1" });
            }
            else if (string.IsNullOrEmpty(a.Title) && a.Channels >= 3)
            {
                cmd.AddRange(new[] { $"-metadata:s:a:{k}", $"title=Original {Fmt.LayoutName(a.Channels)}" });
            }
        }
        if (flags != null && !flags.IsEmpty)
        {
            AddFlagArgs(cmd, flags.Changes);
            cmd.AddRange(new[] { "-default_mode", "passthrough" });    // the output is always mkv here
        }
        return cmd;
    }

    /// <summary>Copy every stream into a new file, changing only default / forced flags. Used when a file needs
    /// a flag correction and mkvpropedit is not available. Caller appends "-progress ... output".</summary>
    public static List<string> BuildFlagCopy(string input, string outPath, FlagPlan plan)
    {
        var cmd = new List<string>(Prefix) { "-i", input, "-map", "0", "-c", "copy" };
        AddFlagArgs(cmd, plan.Changes);
        string ext = Path.GetExtension(outPath);
        if (ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase))
            cmd.AddRange(new[] { "-default_mode", "passthrough" });     // write exactly the flags the source had, plus our changes
        if (RemuxPlanner.Mp4Like.Contains(ext))
            cmd.AddRange(new[] { "-movflags", "+use_metadata_tags" });   // lets mp4 keep custom tags
        return cmd;
    }

    /// <summary>"-disposition:s:0 -default-forced": relative edits, so a track's other flags (SDH, commentary ...) survive.</summary>
    private static void AddFlagArgs(List<string> cmd, IEnumerable<FlagChange> changes)
    {
        foreach (var g in changes.GroupBy(c => (c.Kind, c.Ordinal)).OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Ordinal))
            cmd.AddRange(new[] { $"-disposition:{g.Key.Kind}:{g.Key.Ordinal}",
                                 string.Concat(g.Select(c => (c.Value ? "+" : "-") + c.Flag)) });
    }

    /// <summary>One short clip with every profile as a separate stereo audio track plus the untouched
    /// original, so profiles can be compared on the same scene.</summary>
    public static List<string> BuildSample(
        string input, string outPath, AudioStream src, string start, int lengthSeconds,
        double duckDepth, string? language)
    {
        int n = Profiles.SampleSet.Count;
        var graphs = new List<string>
        {
            $"[0:{src.Index}]asplit={n}" + string.Concat(Enumerable.Range(0, n).Select(i => $"[s{i}]")),
        };
        var maps = new List<string>();
        for (int i = 0; i < n; i++)
        {
            var r = FilterGraph.Build(Profiles.Get(Profiles.SampleSet[i].Profile), $"[s{i}]", src.Channels, $"p{i}_", duckDepth, false);
            graphs.Add(r.Graph);
            maps.AddRange(new[] { "-map", r.Out20 });
        }
        string? lang = src.Language ?? (string.IsNullOrEmpty(language) ? null : language);

        var cmd = new List<string>(Prefix)
        {
            "-ss", start, "-t", lengthSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", input, "-filter_complex", string.Join(";", graphs), "-map", "0:v:0",
        };
        cmd.AddRange(maps);
        cmd.AddRange(new[] { "-map", $"0:{src.Index}", "-c:v", "copy", "-c:a", "copy" });
        for (int i = 0; i < n; i++)
        {
            cmd.AddRange(new[] { $"-c:a:{i}", "aac", $"-b:a:{i}", Profiles.AacBitrate, $"-ar:a:{i}", Profiles.OutputRate,
                                 $"-metadata:s:a:{i}", $"title={Profiles.SampleSet[i].Title}" });
            if (lang != null) cmd.AddRange(new[] { $"-metadata:s:a:{i}", $"language={lang}" });
            cmd.AddRange(new[] { $"-disposition:a:{i}", i == 1 ? "default" : "0" });
        }
        cmd.AddRange(new[] { $"-metadata:s:a:{n}", $"title={(char)('A' + n)} - Original, untouched",
                             $"-disposition:a:{n}", "0", outPath });
        return cmd;
    }
}
