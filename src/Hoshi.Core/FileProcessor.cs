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

        // New mixes are always built from the first ORIGINAL track.
        var originals = info.Streams.Where(s => !s.Generated).ToList();
        var generated = info.Streams.Where(s => s.Generated).ToList();
        var src = originals.FirstOrDefault();
        bool already = info.Marker != null || generated.Count > 0 || (_state?.IsDone(path) ?? false);
        bool needsMix = src != null && src.Channels >= 3 && !(already && !_o.Redo);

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
            temp = final = Path.Combine(dir, stem + (mix ? "_stereo" : "") + outSuffix);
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
                string verb = already && _o.Redo ? "rebuild" : "add";
                string tracks = _o.Keep21Track ? "2.0 + 2.1" : "2.0";
                msg = $"({verb} {tracks}, keep original {Fmt.LayoutName(src!.Channels)}{(toMkv ? ", remux to mkv" : "")})";
                st = FileStatus.WouldConvert;
            }
            else { msg = "(remux to mkv)"; st = FileStatus.WouldRemux; }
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
                                      plan.SubCodecs, plan.CoverVideoIndexes)
            : CommandBuilder.BuildRemux(path, info.Streams, info.Marker, plan.SubCodecs, plan.CoverVideoIndexes);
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
            ? await VerifyMixAsync(temp, originals.Count, _o.Keep21Track, duration, ct).ConfigureAwait(false)
            : RemuxPlanner.Verify(await _probe.GetStreamSummaryAsync(temp, ct).ConfigureAwait(false), summary,
                                  await _probe.GetDurationSecondsAsync(temp, ct).ConfigureAwait(false), duration);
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
        job.CleanTemp = false;

        _state?.Record(final, mix ? profile.Name : "remux");
        foreach (var n in plan.Notes) _report.Note(path, n);
        if (toMkv) _report.Renamed();
        _mon.Log("COMPLETE", "orange", $"-> {Path.GetFileName(final)}");
        return Done(mix ? FileStatus.Converted : FileStatus.Remuxed, null, final);
    }

    /// <summary>Sanity-check a finished file BEFORE the original is replaced: track layout (new 2.0,
    /// optional 2.1, then every original) and a matching duration (catches truncated output).</summary>
    private async Task<(bool, string)> VerifyMixAsync(string path, int nOriginals, bool want21, double? srcDuration, CancellationToken ct)
    {
        var info = await _probe.GetAudioInfoAsync(path, ct).ConfigureAwait(false);
        if (info is null) return (false, "the new file could not be read back");
        var st = info.Streams;
        int nGen = want21 ? 2 : 1;
        if (st.Count != nOriginals + nGen)
            return (false, $"expected {nOriginals + nGen} audio tracks, found {st.Count}");
        if (st[0].Channels != 2 || (want21 && st[1].Channels != 3))
            return (false, "the new 2.0 / 2.1 tracks are not in the expected layout");
        var outDuration = await _probe.GetDurationSecondsAsync(path, ct).ConfigureAwait(false);
        return RemuxPlanner.DurationMatches(outDuration, srcDuration);
    }
}
