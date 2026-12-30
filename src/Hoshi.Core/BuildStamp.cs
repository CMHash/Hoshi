using System.Globalization;

namespace Hoshi.Core;

/// <summary>What built the Hoshi tracks in a file. Stored inside the file, so it survives renames and can never
/// disagree with the audio. Redo skips a file whose stamp matches the current mix version and settings.</summary>
public sealed record BuildStamp(int Version, string Profile, double DuckDepthDb, bool Has21, DateTime BuiltUtc)
{
    public const string Tag = "HOSHI_BUILD";

    /// <summary>Raise this when a fix changes how the audio sounds, and set RequiredVersion for the profiles it affects.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Oldest build that is still good for a profile. 0 also accepts files made before stamps existed:
    /// the 1.1.3.0 sync fix only concerned the profiles that duck.</summary>
    public static int RequiredVersion(MixProfile p) => p.Duck ? 1 : 0;

    public override string ToString() => string.Format(CultureInfo.InvariantCulture,
        "v={0};profile={1};duck={2};21={3};at={4:yyyy-MM-ddTHH:mm:ss.fffZ}", Version, Profile, DuckDepthDb, Has21 ? 1 : 0, BuiltUtc);

    public static BuildStamp? Parse(string? text)
    {
        var d = (text ?? "").Split(';').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
            .GroupBy(x => x[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        var inv = CultureInfo.InvariantCulture;
        if (d.TryGetValue("v", out var v) && int.TryParse(v, NumberStyles.Integer, inv, out var version)
            && d.TryGetValue("profile", out var profile)
            && d.TryGetValue("duck", out var k) && double.TryParse(k, NumberStyles.Float, inv, out var duck)
            && d.TryGetValue("21", out var has21)
            && d.TryGetValue("at", out var a) && DateTime.TryParse(a, inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            return new BuildStamp(version, profile, duck, has21 == "1", at);
        return null;
    }

    /// <summary>True when Redo has nothing to gain by rebuilding this file.</summary>
    public static bool IsCurrent(AudioInfo info, HoshiOptions o)
    {
        var stamp = Parse(info.Build);
        if (o.RebuildBefore is DateTime cutoff && (stamp is null || stamp.BuiltUtc < cutoff)) return false;
        var p = Profiles.Get(o.Profile);
        if (stamp is null)
            return RequiredVersion(p) == 0 && info.Marker == p.Name
                   && info.Streams.Count(s => s.Generated) == (o.Keep21Track ? 2 : 1);
        return stamp.Version >= RequiredVersion(p) && stamp.Profile == p.Name && stamp.Has21 == o.Keep21Track
               && (!p.Duck || Math.Abs(stamp.DuckDepthDb - o.DuckDepthDb) < 0.01);
    }
}

/// <summary>Remembers when a forced rebuild of the library started, so that after a power cut or cancel the
/// next forced run carries on instead of starting again.</summary>
public static class ForceRedo
{
    public static DateTime Begin(string file, bool remember)
    {
        try
        {
            if (DateTime.TryParse(File.ReadAllText(file), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var saved))
                return saved.ToUniversalTime();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var now = DateTime.UtcNow;
        if (remember)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.WriteAllText(file + ".tmp", now.ToString("O", CultureInfo.InvariantCulture));
            File.Move(file + ".tmp", file, overwrite: true);
        }
        return now;
    }

    public static void Complete(string file)
    {
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
