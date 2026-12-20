using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hoshi.Core;

/// <summary>Remembers which files were processed (path + size): a second guard in case a container
/// drops the STEREO_FIX tag. Same JSON shape as the Python script's state file.</summary>
public sealed class ProcessedState
{
    private sealed class Entry
    {
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("mode")] public string Mode { get; set; } = "";
    }

    private readonly string _path;
    private readonly object _l = new();
    private Dictionary<string, Entry> _data = new();

    public ProcessedState(string path)
    {
        _path = path;
        try { _data = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _data = new(); }
    }

    public bool IsDone(string file)
    {
        lock (_l)
        {
            try { return _data.TryGetValue(file, out var e) && e.Size == new FileInfo(file).Length; }
            catch (IOException) { return false; }
        }
    }

    /// <summary>The mode recorded for this file (profile name or "remux"), or null when it is not remembered.</summary>
    public string? ModeOf(string file)
    {
        lock (_l)
        {
            try { return _data.TryGetValue(file, out var e) && e.Size == new FileInfo(file).Length ? e.Mode : null; }
            catch (IOException) { return null; }
        }
    }

    public void Record(string file, string mode)
    {
        lock (_l)
        {
            try
            {
                _data[file] = new Entry { Size = new FileInfo(file).Length, Mode = mode };
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_data));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a safety net; never fail a conversion over it */ }
        }
    }
}
