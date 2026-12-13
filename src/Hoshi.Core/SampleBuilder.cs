using System.Text.RegularExpressions;

namespace Hoshi.Core;

/// <summary>Builds the A-F comparison clip (--sample in hoshi.py).</summary>
public static class SampleBuilder
{
    private static readonly Regex StartRe = new(@"^(\d+(\.\d+)?|\d{1,2}:\d{2}:\d{2}(\.\d+)?)$", RegexOptions.Compiled);

    public sealed record SampleResult(string? Path, string? Error);

    public static async Task<SampleResult> BuildAsync(
        ToolPaths tools, string srcPath, string outDir, string start, int lengthSeconds,
        double duckDepth, string? language, CancellationToken ct)
    {
        if (!File.Exists(srcPath)) return new(null, $"'{srcPath}' is not a file.");
        start = (start ?? "").Trim();
        if (!StartRe.IsMatch(start)) return new(null, "Start must be HH:MM:SS or a number of seconds.");
        lengthSeconds = Math.Clamp(lengthSeconds, 10, 600);

        var probe = new MediaProbe(tools);
        var info = await probe.GetAudioInfoAsync(srcPath, ct).ConfigureAwait(false);
        var src = info?.Streams.FirstOrDefault(s => !s.Generated);
        if (src is null) return new(null, $"No audio found in {System.IO.Path.GetFileName(srcPath)}.");
        if (src.Channels < 3)
            return new(null, $"{System.IO.Path.GetFileName(srcPath)} has only {src.Channels} audio channel(s) in its first track, so there is nothing to compare.");

        Directory.CreateDirectory(outDir);
        string outPath = System.IO.Path.Combine(outDir, System.IO.Path.GetFileNameWithoutExtension(srcPath) + "_SAMPLE.mkv");
        var cmd = CommandBuilder.BuildSample(srcPath, outPath, src, start, lengthSeconds, duckDepth, language);
        var r = await Proc.RunAsync(tools.Ffmpeg, cmd, ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch (IOException) { }
            string tail = r.StdErr.Length > 800 ? r.StdErr[^800..] : r.StdErr;
            return new(null, "ffmpeg failed: " + tail.Trim());
        }
        return new(outPath, null);
    }
}
