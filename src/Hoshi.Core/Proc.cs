using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hoshi.Core;

public sealed record ProcResult(int ExitCode, string StdOut, string StdErr);

internal static class Proc
{
    public static ProcessStartInfo Psi(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Titles in accented / non-Latin scripts must survive (hoshi.py notes item 16).
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    public static async Task<ProcResult> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        using var p = new Process { StartInfo = Psi(exe, args) };
        p.Start();
        using var reg = ct.Register(() => Kill(p));
        // Read both pipes at once; reading only one can deadlock when the other fills up.
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        try
        {
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            throw;
        }
        // If the process was killed by a cancel just before the wait started, the wait returns
        // normally with a bogus exit code: treat that as a cancel, never as "file unreadable".
        ct.ThrowIfCancellationRequested();
        return new ProcResult(p.ExitCode, await so.ConfigureAwait(false), await se.ConfigureAwait(false));
    }
}

internal static class FfmpegRunner
{
    private static readonly Regex TimeRe =
        new(@"^out_time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Runs ffmpeg with "-progress pipe:1" already in <paramref name="args"/>, turning its key=value
    /// lines into percent / bytes written / rolling MB/s. Throws OperationCanceledException when
    /// cancelled (the process tree is killed first).
    /// </summary>
    public static async Task<(int ExitCode, string StderrTail)> RunAsync(
        string ffmpeg, IEnumerable<string> args, double? duration,
        Action<FfProgress>? onProgress, CancellationToken ct)
    {
        using var p = new Process { StartInfo = Proc.Psi(ffmpeg, args) };
        p.Start();
        using var reg = ct.Register(() => Proc.Kill(p));

        // Drain stderr concurrently or ffmpeg can block on a full pipe and freeze the job.
        var stderrTask = Task.Run(async () =>
        {
            var sb = new StringBuilder();
            string? l;
            while ((l = await p.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                sb.AppendLine(l);
                if (sb.Length > 16000) sb.Remove(0, sb.Length - 8000);
            }
            return sb.ToString();
        });

        var samples = new Queue<(DateTime T, long B)>();   // ~10 s of (time, bytes) for a rolling speed
        double pct = 0, rate = 0;
        long written = 0;
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            line = line.Trim();
            if (line.StartsWith("total_size=", StringComparison.Ordinal))
            {
                if (long.TryParse(line.AsSpan(11), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w))
                {
                    written = w;
                    var now = DateTime.UtcNow;
                    samples.Enqueue((now, w));
                    while (samples.Count > 20) samples.Dequeue();
                    var old = samples.Peek();
                    var dt = (now - old.T).TotalSeconds;
                    rate = dt > 0 ? (w - old.B) / dt / 1e6 : 0;
                }
            }
            else if (duration is > 0 && TimeRe.Match(line) is { Success: true } m)
            {
                double elapsed = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                               + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                               + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                pct = Math.Clamp(elapsed / duration.Value * 100, 0, 100);
            }
            else if (line == "progress=end")
            {
                pct = 100;
            }

            if (line.StartsWith("progress=", StringComparison.Ordinal))
                onProgress?.Invoke(new FfProgress(Math.Round(pct, 1), written, rate));
        }

        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var tail = await stderrTask.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, tail);
    }
}
