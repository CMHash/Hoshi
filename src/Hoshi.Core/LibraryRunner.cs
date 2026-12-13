namespace Hoshi.Core;

/// <summary>Scan folders and process every video in a (usually single-file) worker pool (main() in hoshi.py).</summary>
public sealed class LibraryRunner
{
    private readonly ToolPaths _tools;
    private readonly HoshiOptions _o;
    private readonly ProcessedState? _state;
    private readonly RunMonitor _mon;

    public LibraryRunner(ToolPaths tools, HoshiOptions options, ProcessedState? state, RunMonitor monitor)
    {
        _tools = tools; _o = options; _state = state; _mon = monitor;
    }

    /// <summary>Throws InvalidOperationException if ffmpeg / ffprobe cannot be started.</summary>
    public static async Task CheckToolsAsync(ToolPaths tools, CancellationToken ct)
    {
        foreach (var exe in new[] { tools.Ffmpeg, tools.Ffprobe })
        {
            try
            {
                var r = await Proc.RunAsync(exe, new[] { "-version" }, ct).ConfigureAwait(false);
                if (r.ExitCode != 0) throw new InvalidOperationException($"'{exe}' did not run correctly.");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException($"'{exe}' was not found. Set the ffmpeg path in the Hoshi settings.");
            }
        }
    }

    /// <summary>First line of "ffmpeg -version", or null if it cannot be run.</summary>
    public static async Task<string?> FfmpegVersionAsync(ToolPaths tools, CancellationToken ct)
    {
        try
        {
            var r = await Proc.RunAsync(tools.Ffmpeg, new[] { "-version" }, ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? r.StdOut.Split('\n').FirstOrDefault()?.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    public async Task<RunSummary> RunAsync(IReadOnlyList<string> roots, string trigger, CancellationToken ct, IProgress<double>? overall = null)
    {
        var started = DateTime.UtcNow;
        var report = new RunReport();
        var profile = Profiles.Get(_o.Profile);
        string mode = (_o.DryRun ? "simulation" : _o.Redo ? "redo" : "run");
        _mon.Begin(mode, profile.Name, _o.DryRun);
        bool cancelled = false;
        int scanned = 0;
        try
        {
            await CheckToolsAsync(_tools, ct).ConfigureAwait(false);
            _mon.Log("HAILING", "ice", "Hailing frequencies open.");
            foreach (var r in roots) _mon.Log("SCANNING", "ice", $"COMPUTER: SCANNING {r} FOR AUDIO ANOMALIES...");

            var files = await Task.Run(() => Scanner.Find(roots, _o.Extensions), ct).ConfigureAwait(false);
            scanned = files.Count;
            if (files.Count == 0)
            {
                _mon.Log("NO SIGNAL", "gold", "No video files found in the selected libraries.");
            }
            else
            {
                _mon.SetTotal(files.Count);
                int workers = Math.Max(1, _o.Workers);
                _mon.Log("SCAN", "text", $"SCAN COMPLETE: {files.Count} file(s) detected.");
                _mon.Log("PROFILE", "text", $"MIX PROFILE: {profile.Name.ToUpperInvariant()}   |   ALLOCATING {workers} PARALLEL PROCESSING THREAD(S).");
                _mon.Log("WORKING", "ice", "Working.");

                var processor = new FileProcessor(_tools, _o, _mon, report, _state);
                await Parallel.ForEachAsync(files,
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                    async (file, token) =>
                    {
                        string name = Path.GetFileName(file);
                        _mon.FileStarted(name);
                        try
                        {
                            await processor.ProcessAsync(file, p =>
                            {
                                _mon.FileProgress(name, p);
                                overall?.Report(_mon.Percent());
                            }, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            report.Count(FileStatus.Error);
                            _mon.Log("RED ALERT", "alert", $"Unexpected failure on {name}: {ex.Message}");
                        }
                        finally
                        {
                            _mon.FileFinished(name);
                            overall?.Report(_mon.Percent());
                        }
                    }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            _mon.Log("CANCELLED", "gold", "Run cancelled. Unfinished files were left untouched.");
        }
        finally
        {
            _mon.End();
        }

        var summary = RunSummary.Build(report, scanned, started, _o.DryRun, cancelled, profile.Name, trigger);
        _mon.Log("LOG", "orange", "HOSHI'S LOG, stardate " + summary.Stardate + ". Awaiting further instructions.");
        return summary;
    }
}
