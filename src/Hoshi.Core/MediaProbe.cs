using System.Globalization;
using System.Text.Json;

namespace Hoshi.Core;

/// <summary>ffprobe wrappers (get_audio_info, get_stream_summary, get_duration_seconds in hoshi.py).</summary>
public sealed class MediaProbe
{
    /// <summary>Tag written into converted files so they are never processed twice.</summary>
    public const string MarkerTag = "STEREO_FIX";
    /// <summary>Tag (and title prefixes) marking audio tracks Hoshi generated, so redo can rebuild them.</summary>
    public const string GenTag = "C2S_GENERATED";
    public static readonly string[] GenTitlePrefixes = { "Stereo 2.0 - ", "2.1 - " };

    private readonly ToolPaths _tools;
    public MediaProbe(ToolPaths tools) => _tools = tools;

    private async Task<JsonDocument?> ProbeAsync(IEnumerable<string> args, CancellationToken ct)
    {
        try
        {
            var r = await Proc.RunAsync(_tools.Ffprobe, args, ct).ConfigureAwait(false);
            if (r.ExitCode != 0) return null;
            return JsonDocument.Parse(r.StdOut);
        }
        catch (JsonException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static Dictionary<string, string> Tags(JsonElement parent)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (parent.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object)
            foreach (var kv in t.EnumerateObject())
                d[kv.Name.ToLowerInvariant()] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() ?? "" : kv.Value.ToString();
        return d;
    }

    private static bool Flag(JsonElement stream, string name) =>
        stream.TryGetProperty("disposition", out var d) && d.ValueKind == JsonValueKind.Object
        && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0;

    /// <summary>Subtitle tracks with their default / forced flags, in file order. Null if the file cannot be probed.</summary>
    public async Task<List<SubtitleStream>?> GetSubtitlesAsync(string path, CancellationToken ct)
    {
        using var doc = await ProbeAsync(new[]
        {
            "-v", "error", "-select_streams", "s",
            "-show_entries", "stream=index:stream_disposition=default,forced",
            "-of", "json", path,
        }, ct).ConfigureAwait(false);
        if (doc is null) return null;
        var list = new List<SubtitleStream>();
        if (doc.RootElement.TryGetProperty("streams", out var arr))
        {
            int ord = 0;
            foreach (var s in arr.EnumerateArray())
                list.Add(new SubtitleStream(ord++, Flag(s, "default"), Flag(s, "forced")));
        }
        return list;
    }

    /// <summary>Audio streams plus which ones Hoshi generated. Null if the file cannot be probed.</summary>
    public async Task<AudioInfo?> GetAudioInfoAsync(string path, CancellationToken ct)
    {
        using var doc = await ProbeAsync(new[]
        {
            "-v", "error", "-select_streams", "a",
            "-show_entries", "stream=index,channels:stream_tags:stream_disposition=default:format_tags",
            "-of", "json", path,
        }, ct).ConfigureAwait(false);
        if (doc is null) return null;

        var streams = new List<AudioStream>();
        if (doc.RootElement.TryGetProperty("streams", out var arr))
        {
            foreach (var s in arr.EnumerateArray())
            {
                var tags = Tags(s);
                tags.TryGetValue("title", out var title);
                tags.TryGetValue("language", out var lang);
                int channels = s.TryGetProperty("channels", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                bool isDefault = Flag(s, "default");
                bool gen = (tags.TryGetValue(GenTag.ToLowerInvariant(), out var gv) && !string.IsNullOrEmpty(gv))
                           || GenTitlePrefixes.Any(pre => (title ?? "").StartsWith(pre, StringComparison.Ordinal));
                streams.Add(new AudioStream(
                    s.GetProperty("index").GetInt32(), channels,
                    string.IsNullOrEmpty(lang) || lang == "und" ? null : lang,
                    title ?? "", gen, isDefault));
            }
        }

        string? marker = null, build = null;
        if (doc.RootElement.TryGetProperty("format", out var fmt))
        {
            var ft = Tags(fmt);
            if (ft.TryGetValue(MarkerTag.ToLowerInvariant(), out var mv) && !string.IsNullOrEmpty(mv)) marker = mv;
            if (ft.TryGetValue(BuildStamp.Tag.ToLowerInvariant(), out var bv)) build = bv;
        }

        // mp4/mov can't keep per-track tags or titles, so fall back on our fixed layout:
        // a marked file whose first two audio tracks are 2.0 and 2.1 was made by us.
        if (marker != null && !streams.Any(s => s.Generated) && streams.Count >= 3
            && streams[0].Channels == 2 && streams[1].Channels == 3)
        {
            streams[0] = streams[0].AsGenerated();
            streams[1] = streams[1].AsGenerated();
        }
        return new AudioInfo(streams, marker, build);
    }

    /// <summary>All streams as (index, type, codec, attached_pic). Null if the file cannot be probed.</summary>
    public async Task<List<StreamEntry>?> GetStreamSummaryAsync(string path, CancellationToken ct)
    {
        using var doc = await ProbeAsync(new[]
        {
            "-v", "error",
            "-show_entries", "stream=index,codec_type,codec_name:stream_disposition=attached_pic",
            "-of", "json", path,
        }, ct).ConfigureAwait(false);
        if (doc is null) return null;
        var list = new List<StreamEntry>();
        if (doc.RootElement.TryGetProperty("streams", out var arr))
        {
            foreach (var s in arr.EnumerateArray())
            {
                bool pic = s.TryGetProperty("disposition", out var d) && d.ValueKind == JsonValueKind.Object
                           && d.TryGetProperty("attached_pic", out var ap) && ap.ValueKind == JsonValueKind.Number && ap.GetInt32() != 0;
                list.Add(new StreamEntry(
                    s.GetProperty("index").GetInt32(),
                    s.TryGetProperty("codec_type", out var t) ? t.GetString() ?? "" : "",
                    s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "unknown" : "unknown",
                    pic));
            }
        }
        return list;
    }

    public async Task<double?> GetDurationSecondsAsync(string path, CancellationToken ct)
    {
        using var doc = await ProbeAsync(new[]
        {
            "-v", "error", "-show_entries", "format=duration", "-of", "json", path,
        }, ct).ConfigureAwait(false);
        if (doc is null) return null;
        try
        {
            var s = doc.RootElement.GetProperty("format").GetProperty("duration").GetString();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        }
        catch (KeyNotFoundException) { return null; }
    }
}
