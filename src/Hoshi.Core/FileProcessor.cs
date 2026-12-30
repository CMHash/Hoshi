namespace Hoshi.Core;

/// <summary>
/// Process ONE file end to end (convert_to_stereo in hoshi.py):
///   1. probe the audio and decide what the file needs: a new mix, only a container change to mkv, or nothing
///   2. choose temp / final names (mp4-like files become .mkv)
///   3. for mp4-like files, check they can be remuxed safely
///   4. dry run? report and stop
///   5. run ffmpeg while reporting progress
///   6. verify the new file (tracks, layout, duration)
///   7. replace the original
/// The original is only touched in step 7, after everything else has succeeded.
/// Files that need nothing else but a different default audio track or subtitles that must not switch on by
/// themselves get a flag-only correction (FixFlagsAsync): in place with mkvpropedit, or a stream copy with ffmpeg.
/// </summary>
public sealed class FileProcessor
{
    private sealed class Job { public string? Temp; public bool CleanTemp = true; }

    private readonly ToolPaths _tools;
    private readonly MediaProbe _probe;
    private readonly HoshiOptions _o;
    private readonly RunMonitor _mon;
    private readonly RunReport _report;
    private readonly ProcessedState? _state;

    public FileProcessor(ToolPaths tools, HoshiOptions options, RunMonitor monitor, RunReport report, ProcessedState? state)
    {
        _tools = tools; _o = options; _mon = monitor; _report = report; _state = state;
        _probe = new MediaProbe(tools);
    }

    public async Task<FileResult> ProcessAsync(string path, Action<FfProgress>? onProgress, CancellationToken ct)
    {
        var job = new Job();
        bool toMkv = _o.RemuxToMkv && RemuxPlanner.Mp4Like.Contains(Path.GetExtension(path));
        string name = Path.GetFileName(path);
        FileResult result;
        try
        {
            result = await CoreAsync(path, name, toMkv, job, onProgress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Cleanup(job);
            result = new FileResult(path, FileStatus.Cancelled, "cancelled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            Cleanup(job);
            if (toMkv) _report.NotRemuxed(path, "file operation failed: " + ex.Message);
            _mon.Log("RED ALERT", "alert", $"Unable to comply. {name}: {ex.Message} Original left untouched.");
            result = new FileResult(path, FileStatus.Error, ex.Message);
        }
        _report.Count(result.Status);
        return result;
    }

    private static void Cleanup(Job job)
    {
        if (job.CleanTemp && job.Temp != null)
        {
            try { if (File.Exists(job.Temp)) File.Delete(job.Temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static long? FreeBytes(string dir)
    {
        try { return new DriveInfo(dir).AvailableFreeSpace; } catch { return null; }
    }

    private async Task<FileResult> CoreAsync(string path, string name, bool toMkv, Job job,
                                             Action<FfProgress>? onProgress, CancellationToken ct)
    {
        void Fail(string reason) { if (toMkv) _report.NotRemuxed(path, reason); }
        FileResult Done(FileStatus s, string? msg = null, string? final = null) => new(path, s, msg, final);

        // 1. Probe and decide.
        var info = await _probe.GetAudioInfoAsync(path, ct).ConfigureAwait(false);
        if (info is null)
        {
            Fail("the file could not be read (damaged?)");
            _mon.Log("NO SIGNAL", "gold", $"Unable to comply. Cannot read: {name}");
            return Done(FileStatus.Skipped, "cannot be read");
        }

        // Subtitle flags only matter when the setting is on, so the extra ffprobe call is skipped otherwise.
        var subs = _o.ClearDefaultSubtitles
            ? await _probe.GetSubtitlesAsync(path, ct).ConfigureAwait(false) ?? new List<SubtitleStream>()
            : new List<SubtitleStream>();

        // New mixes are always built from the first ORIGINAL track.
        var originals = info.Streams.Where(s => !s.Generated).ToList();
        var generated = info.Streams.Where(s => s.Generated).ToList();
        var src = originals.FirstOrDefault();
        bool already = info.Marker != null || generated.Count > 0 || (_state?.IsDone(path) ?? false);
        // Keep-original mode: the Hoshi tracks of "film" live in "film_stereo", so that copy decides what is left to do.
        string stemIn = Path.GetFileNameWithoutExtension(path);
        string dirIn = Path.GetDirectoryName(path) ?? ".";
        bool isCopy = _o.KeepOriginalFile && already && stemIn.EndsWith("_stereo", StringComparison.Ordinal);
        bool hasOriginal = isCopy && _o.Extensions.Any(e => File.Exists(Path.Combine(dirIn, stemIn[..^"_stereo".Length] + e)));
        AudioInfo? copy = null;
        if (_o.KeepOriginalFile && !isCopy)
        {
            string copyPath = Path.Combine(dirIn, stemIn + "_stereo" + (toMkv ? ".mkv" : Path.GetExtension(path)));
            if (File.Exists(copyPath)) copy = await _probe.GetAudioInfoAsync(copyPath, ct).ConfigureAwait(false);
            if (copy?.Marker == null) copy = null;
        }
        bool done = already || copy != null;
        bool needsMix = src != null && src.Channels >= 3 && !hasOriginal
                        && (!done || (_o.Redo && !BuildStamp.IsCurrent(copy ?? info, _o)));
        if (copy != null && !needsMix)
        {
            _mon.Log("NOMINAL", "periwinkle", $"Already processed: {name}");
            return Done(FileStatus.AlreadyStereo);
        }
        var flagPlan = FlagPlanner.Plan(info.Streams, subs, _o);   // what the settings ask for, compared with what the file has

        if (!needsMix && !toMkv)
        {
            if (info.Streams.Count == 0)
            {
                _mon.Log("NO SIGNAL", "gold", $"No audio stream found: {name}");
                return Done(FileStatus.Skipped, "no audio stream");
            }
            if (src is null)
            {
                _mon.Log("NO SIGNAL", "gold", $"Only generated tracks found: {name}");
                return Done(FileStatus.Skipped, "only generated tracks");
            }
            // Nothing to build: but the default audio / subtitle flags may still differ from the settings.
            // In keep-original mode only files Hoshi itself made are edited; other originals stay untouched.
            if (!flagPlan.IsEmpty && (already || !_o.KeepOriginalFile))
                return await FixFlagsAsync(path, name, flagPlan, job, onProgress, ct).ConfigureAwait(false);
            _mon.Log("NOMINAL", "periwinkle", src.Channels < 3 ? $"Already stereo: {name}" : $"Already processed: {name}");
            return Done(FileStatus.AlreadyStereo);
        }

        bool mix = needsMix;
        string ext = Path.GetExtension(path);
        string outSuffix = toMkv ? ".mkv" : ext;
        string dir = Path.GetDirectoryName(path) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);

        // 2. File names. keep-original: "<name>_stereo.<ext>" (or plain "<name>.mkv" for a pure remux) and the
        // original stays; otherwise a "_tmp_stereo" file is built next to the original and moved over it at the end.
        string temp, final;
        if (_o.KeepOriginalFile)
        {
            // Built under a temporary name, so a power cut never leaves a half-written file that looks finished.
            // A "_stereo" copy whose original is gone is rebuilt in place.
            final = Path.Combine(dir, stem + (mix && !isCopy ? "_stereo" : "") + outSuffix);
            temp = Path.Combine(dir, Path.GetFileNameWithoutExtension(final) + "_tmp_stereo" + outSuffix);
        }
        else
        {
            temp = Path.Combine(dir, stem + "_tmp_stereo" + outSuffix);
            final = Path.ChangeExtension(path, outSuffix);
        }

        // 3. mp4 -> mkv safety check (unsupported tracks, name clashes).
        List<StreamEntry>? summary = null;
        var plan = new RemuxPlanner.Plan(true, "", new(), new(), new());
        if (toMkv)
        {
            summary = await _probe.GetStreamSummaryAsync(path, ct).ConfigureAwait(false);
            plan = RemuxPlanner.Make(summary, path, final);
            if (!plan.Ok)
            {
                _report.NotRemuxed(path, plan.Reason);
                _mon.Log("NOT REMUXED", "gold", $"Unable to comply. {name}: {plan.Reason}");
                return Done(FileStatus.NotRemuxed, plan.Reason);
            }
        }

        int nGen = _o.Keep21Track ? 2 : 1;
        var profile = Profiles.Get(_o.Profile);

        // 4. Dry run: report only.
        if (_o.DryRun)
        {
            string msg; FileStatus st;
            if (mix)
            {
                string verb = done && _o.Redo ? "rebuild" : "add";
                string tracks = _o.Keep21Track ? "2.0 + 2.1" : "2.0";
                string extra = (_o.DefaultAudio != DefaultAudioChoice.Stereo ? $", default audio: {DefaultAudioText(_o.DefaultAudio)}" : "")
                             + (flagPlan.HasSubtitleChanges ? $", subtitles off by default on {flagPlan.SubtitleTracks} track(s)" : "");
                msg = $"({verb} {tracks}, keep original {Fmt.LayoutName(src!.Channels)}{(toMkv ? ", remux to mkv" : "")}{extra})";
                st = FileStatus.WouldConvert;
            }
            else { msg = "(remux to mkv" + (flagPlan.IsEmpty ? "" : ", " + flagPlan.Text) + ")"; st = FileStatus.WouldRemux; }
            _mon.Log("SIMULATED", "violet", $"{name}  {msg}");
            return Done(st, msg);
        }

        // Disk space: a full temporary copy is built next to the original.
        long size = new FileInfo(path).Length;
        var free = FreeBytes(dir);
        if (free is long f && f < size + _o.FreeSpaceHeadroomBytes)
        {
            string reason = $"not enough free disk space ({f / 1_000_000_000.0:F1} GB free, about {(size + _o.FreeSpaceHeadroomBytes) / 1_000_000_000.0:F1} GB needed)";
            Fail(reason);
            _mon.Log("RED ALERT", "alert", $"Unable to comply. {name}: {reason}");
            return Done(FileStatus.Error, reason);
        }

        double? duration = await _probe.GetDurationSecondsAsync(path, ct).ConfigureAwait(false);

        // 5. Run ffmpeg. "-progress pipe:1" makes it print key=value progress lines.
        List<string> cmd = mix
            ? CommandBuilder.BuildMix(path, temp, originals, profile, _o.DuckDepthDb, _o.Language, _o.Keep21Track,
                                      plan.SubCodecs, plan.CoverVideoIndexes, _o.DefaultAudio, flagPlan)
            : CommandBuilder.BuildRemux(path, info.Streams, info.Marker, plan.SubCodecs, plan.CoverVideoIndexes, flagPlan);
        cmd.AddRange(new[] { "-progress", "pipe:1", "-nostats", temp });

        job.Temp = temp;
        int code; string stderr;
        try
        {
            (code, stderr) = await FfmpegRunner.RunAsync(_tools.Ffmpeg, cmd, duration, onProgress, ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            code = -1; stderr = ex.Message;
        }
        if (code != 0)
        {
            Cleanup(job);
            string last = stderr.Trim().Split('\n').LastOrDefault()?.Trim() ?? "unknown error";
            Fail("ffmpeg failed: " + last);
            string tail = stderr.Length > 800 ? stderr[^800..] : stderr;
            _mon.Log("RED ALERT", "alert", $"ffmpeg failed on {name}: {tail.Trim()} Original left untouched.");
            return Done(FileStatus.Error, "ffmpeg failed: " + last);
        }

        // 6. Never replace the original unless the new file checks out.
        (bool ok, string why) = mix
            ? await VerifyMixAsync(temp, originals.Count, _o.Keep21Track, duration, flagPlan, ct).ConfigureAwait(false)
            : await VerifyRemuxAsync(temp, summary, duration, flagPlan, ct).ConfigureAwait(false);
        if (!ok)
        {
            Cleanup(job);
            Fail("verification failed: " + why);
            _mon.Log("RED ALERT", "alert", $"Verification failed for {name}: {why}. Original left untouched.");
            return Done(FileStatus.Error, "verification failed: " + why);
        }

        // 7. Verified: only now touch the original.
        if (!_o.KeepOriginalFile)
        {
            if (!OperatingSystem.IsWindows())
            {
                // ffmpeg creates the file as the Jellyfin user with default permissions: keep the original's mode.
                try { File.SetUnixFileMode(temp, File.GetUnixFileMode(path)); } catch { /* best effort */ }
            }
            if (string.Equals(final, path, StringComparison.Ordinal))
            {
                File.Move(temp, final, overwrite: true);        // atomic rename over the original
            }
            else
            {
                File.Move(temp, final, overwrite: false);       // new .mkv name first ...
                try { File.Delete(path); }                      // ... then the old file goes
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _report.Note(path, "the new .mkv was written but the original could not be deleted: " + ex.Message);
                }
            }
        }
        else File.Move(temp, final, overwrite: true);
        job.CleanTemp = false;

        _state?.Record(final, mix ? profile.Name : "remux");
        foreach (var n in plan.Notes) _report.Note(path, n);
        if (toMkv) _report.Renamed();
        _mon.Log("COMPLETE", "orange", $"-> {Path.GetFileName(final)}");
        return Done(mix ? FileStatus.Converted : FileStatus.Remuxed, null, final);
    }

    private static string DefaultAudioText(DefaultAudioChoice c) => c switch
    {
        DefaultAudioChoice.Stereo21 => "2.1",
        DefaultAudioChoice.Original => "original",
        _ => "Stereo 2.0",
    };

    private static bool IsMkvPath(string path) => path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sanity-check a finished file BEFORE the original is replaced: track layout (new 2.0,
    /// optional 2.1, then every original), a matching duration (catches truncated output) and, for mkv, that the
    /// right track carries the default flag and the subtitles that had to be switched off are off.</summary>
    private async Task<(bool, string)> VerifyMixAsync(string path, int nOriginals, bool want21, double? srcDuration,
                                                      FlagPlan flagPlan, CancellationToken ct)
    {
        var info = await _probe.GetAudioInfoAsync(path, ct).ConfigureAwait(false);
        if (info is null) return (false, "the new file could not be read back");
        var st = info.Streams;
        if (BuildStamp.Parse(info.Build) is null) return (false, "the build tag is missing from the new file");
        int nGen = want21 ? 2 : 1;
        if (st.Count != nOriginals + nGen)
            return (false, $"expected {nOriginals + nGen} audio tracks, found {st.Count}");
        if (st[0].Channels != 2 || (want21 && st[1].Channels != 3))
            return (false, "the new 2.0 / 2.1 tracks are not in the expected layout");
        if (IsMkvPath(path))
        {
            int chosen = FlagPlanner.DefaultOutputIndex(_o.DefaultAudio, want21);
            for (int i = 0; i < st.Count; i++)
                if (st[i].IsDefault != (i == chosen))
                    return (false, $"the default audio flag is not on the expected track (track {chosen + 1})");
            var (okFlags, whyFlags) = await VerifySubtitleFlagsAsync(path, flagPlan, ct).ConfigureAwait(false);
            if (!okFlags) return (false, whyFlags);
        }
        var outDuration = await _probe.GetDurationSecondsAsync(path, ct).ConfigureAwait(false);
        return RemuxPlanner.DurationMatches(outDuration, srcDuration);
    }

    private async Task<(bool, string)> VerifyRemuxAsync(string path, List<StreamEntry>? srcSummary, double? srcDuration,
                                                        FlagPlan flagPlan, CancellationToken ct)
    {
        var (ok, why) = RemuxPlanner.Verify(await _probe.GetStreamSummaryAsync(path, ct).ConfigureAwait(false), srcSummary,
                                            await _probe.GetDurationSecondsAsync(path, ct).ConfigureAwait(false), srcDuration);
        if (!ok) return (ok, why);
        return await VerifyFlagsAsync(path, flagPlan, ct).ConfigureAwait(false);
    }

    private async Task<(bool, string)> VerifySubtitleFlagsAsync(string path, FlagPlan plan, CancellationToken ct)
    {
        if (!plan.HasSubtitleChanges) return (true, "");
        var subs = await _probe.GetSubtitlesAsync(path, ct).ConfigureAwait(false);
        if (subs is null) return (false, "the new file's subtitle tracks could not be read back");
        foreach (var c in plan.Subtitles)
        {
            if (c.Ordinal >= subs.Count) return (false, "a subtitle track is missing from the new file");
            bool actual = c.Flag == "default" ? subs[c.Ordinal].Default : subs[c.Ordinal].Forced;
            if (actual != c.Value) return (false, $"subtitle track {c.Ordinal + 1}: the {c.Flag} flag did not change");
        }
        return (true, "");
    }

    /// <summary>Every flag in the plan has the wanted value (audio default, subtitle default / forced).</summary>
    private async Task<(bool, string)> VerifyFlagsAsync(string path, FlagPlan plan, CancellationToken ct)
    {
        if (plan.IsEmpty) return (true, "");
        if (plan.HasAudioChanges)
        {
            var info = await _probe.GetAudioInfoAsync(path, ct).ConfigureAwait(false);
            if (info is null) return (false, "the new file could not be read back");
            foreach (var c in plan.Changes.Where(x => x.Kind == 'a'))
                if (c.Ordinal >= info.Streams.Count || info.Streams[c.Ordinal].IsDefault != c.Value)
                    return (false, $"audio track {c.Ordinal + 1}: the default flag did not change");
        }
        return await VerifySubtitleFlagsAsync(path, plan, ct).ConfigureAwait(false);
    }

    private string? SpaceProblem(string path, string dir)
    {
        long size = new FileInfo(path).Length;
        var free = FreeBytes(dir);
        if (free is long f && f < size + _o.FreeSpaceHeadroomBytes)
            return $"not enough free disk space ({f / 1_000_000_000.0:F1} GB free, about {(size + _o.FreeSpaceHeadroomBytes) / 1_000_000_000.0:F1} GB needed)";
        return null;
    }

    /// <summary>
    /// Correct the default / forced flags of a file that needs nothing else. Two ways, both leave every
    /// stream (audio, video, subtitles) untouched:
    ///   - mkvpropedit, for .mkv/.webm: edits the track headers in place, about a second, no extra disk space;
    ///   - ffmpeg stream copy into a temporary file, verified, then moved over the original (like a normal run).
    /// If mkvpropedit fails or the flags did not stick, the ffmpeg copy is used instead.
    /// </summary>
    private async Task<FileResult> FixFlagsAsync(string path, string name, FlagPlan plan, Job job,
                                                 Action<FfProgress>? onProgress, CancellationToken ct)
    {
        FileResult Done(FileStatus s, string? msg = null) => new(path, s, msg, path);

        if (_o.DryRun)
        {
            _mon.Log("SIMULATED", "violet", $"{name}  (correct flags: {plan.Text})");
            return Done(FileStatus.WouldFixFlags, $"(correct flags: {plan.Text})");
        }
        ct.ThrowIfCancellationRequested();
        string? rememberedMode = _state?.ModeOf(path);   // the file's size changes, so its memory entry is re-recorded below

        void Finish()
        {
            if (rememberedMode != null) _state?.Record(path, rememberedMode);
            _mon.Log("COMPLETE", "orange", $"flags corrected: {name}  ({plan.Text})");
        }

        // Fast path: edit the mkv headers in place.
        if (_tools.MkvPropEdit != null && FlagTools.IsMatroska(path))
        {
            string? why = null;
            try
            {
                // Started edits are never interrupted by a cancel: it is over in about a second and a cut-off write could hurt.
                var r = await Proc.RunAsync(_tools.MkvPropEdit, FlagTools.MkvPropEditArgs(path, plan), CancellationToken.None).ConfigureAwait(false);
                if (r.ExitCode >= 2) why = (r.StdOut + r.StdErr).Trim().Split('\n').LastOrDefault()?.Trim() ?? "unknown error";
                else
                {
                    var (ok, reason) = await VerifyFlagsAsync(path, plan, CancellationToken.None).ConfigureAwait(false);
                    if (ok) { Finish(); return Done(FileStatus.FlagsFixed, plan.Text); }
                    why = reason;
                }
            }
            catch (System.ComponentModel.Win32Exception ex) { why = ex.Message; }
            _mon.Log("NOTE", "periwinkle", $"mkvpropedit could not finish {name} ({why}); copying with ffmpeg instead.");
        }

        // Slow path: stream copy with ffmpeg, verified before the original is replaced.
        string dir = Path.GetDirectoryName(path) ?? ".";
        string temp = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_tmp_stereo" + Path.GetExtension(path));
        string? space = SpaceProblem(path, dir);
        if (space != null)
        {
            _mon.Log("RED ALERT", "alert", $"Unable to comply. {name}: {space}");
            return Done(FileStatus.Error, space);
        }
        var srcSummary = await _probe.GetStreamSummaryAsync(path, ct).ConfigureAwait(false);
        double? duration = await _probe.GetDurationSecondsAsync(path, ct).ConfigureAwait(false);
        var cmd = CommandBuilder.BuildFlagCopy(path, temp, plan);
        cmd.AddRange(new[] { "-progress", "pipe:1", "-nostats", temp });

        job.Temp = temp;
        int code; string stderr;
        try { (code, stderr) = await FfmpegRunner.RunAsync(_tools.Ffmpeg, cmd, duration, onProgress, ct).ConfigureAwait(false); }
        catch (System.ComponentModel.Win32Exception ex) { code = -1; stderr = ex.Message; }
        if (code != 0)
        {
            Cleanup(job);
            string last = stderr.Trim().Split('\n').LastOrDefault()?.Trim() ?? "unknown error";
            _mon.Log("RED ALERT", "alert", $"ffmpeg failed while correcting flags on {name}: {last} Original left untouched.");
            return Done(FileStatus.Error, "ffmpeg failed: " + last);
        }

        var (okCopy, whyCopy) = RemuxPlanner.Verify(await _probe.GetStreamSummaryAsync(temp, ct).ConfigureAwait(false), srcSummary,
                                                    await _probe.GetDurationSecondsAsync(temp, ct).ConfigureAwait(false), duration);
        if (okCopy && IsMkvPath(path)) (okCopy, whyCopy) = await VerifyFlagsAsync(temp, plan, ct).ConfigureAwait(false);
        if (!okCopy)
        {
            Cleanup(job);
            _mon.Log("RED ALERT", "alert", $"Verification failed for {name}: {whyCopy}. Original left untouched.");
            return Done(FileStatus.Error, "verification failed: " + whyCopy);
        }

        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(temp, File.GetUnixFileMode(path)); } catch { /* best effort */ }
        }
        File.Move(temp, path, overwrite: true);          // atomic rename over the original
        job.CleanTemp = false;
        Finish();
        return Done(FileStatus.FlagsFixed, plan.Text);
    }
}
