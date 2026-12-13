namespace Hoshi.Core;

/// <summary>A downmix recipe. Matrix = centre / fronts / surrounds; Lfe = bass folded into the 2.0.</summary>
public sealed record MixProfile(
    string Name, double Centre, double Fronts, double Surrounds, double Lfe,
    bool Compress, bool FirmCompressor, bool Duck, string Label, string Description);

/// <summary>Every tunable number from hoshi.py lives here (PROFILES, COMPRESSOR*, LIMITER, DUCK_*).</summary>
public static class Profiles
{
    public const string DefaultName = "cinema";
    public const double DefaultDuckDepth = 9.0;   // dB

    public const string AacBitrate = "256k";      // stereo 2.0 track
    public const string Ac3Bitrate = "384k";      // 2.1 track (AAC cannot carry a 2.1 layout, AC-3 can)
    public const string OutputRate = "48000";     // AC-3 only supports 32/44.1/48 kHz

    public const string Compressor = "acompressor=threshold=0.125:ratio=4:attack=20:release=250:makeup=2";
    public const string CompressorFirm = "acompressor=threshold=0.08:ratio=6:attack=10:release=300:makeup=3";
    public const string Limiter = "alimiter=limit=0.97:level=disabled";

    public const double DuckThreshold = 0.015;
    public const int DuckRatio = 8;
    public const string DuckKeyFilter = "highpass=f=200,lowpass=f=4000";

    public static readonly IReadOnlyList<MixProfile> All = new[]
    {
        new MixProfile("clear", 1.0, 0.50, 0.35, 0, true, false, false, "clear dialogue",
            "Centre at twice the fronts, surrounds lower, gentle compression. LFE stays out of the 2.0."),
        new MixProfile("duck", 1.0, 0.50, 0.35, 0, true, false, true, "clear dialogue + ducking",
            "Like clear, plus music/effects dip while someone speaks."),
        new MixProfile("nightmode", 1.0, 0.30, 0.30, 0, false, false, false, "night mode",
            "Jellyfin's Nightmode Dialogue downmix. Very clear voices, quiet music and effects, no compression."),
        new MixProfile("balanced", 0.6, 0.45, 0.30, 0, false, false, false, "balanced",
            "The mix of the earlier script versions: centre 0.6, fronts 0.45, surrounds 0.3, limiter only."),
        new MixProfile("cinema", 1.0, 0.60, 0.45, 0.5, true, true, true, "cinema",
            "Fuller fronts and surrounds, the film's bass in the 2.0, firmer compression and ducking."),
    };

    public static MixProfile Get(string? name) =>
        All.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? All.First(p => p.Name == DefaultName);

    public static bool Exists(string? name) =>
        All.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Profiles shown side by side in sample mode (profile, track title).</summary>
    public static readonly IReadOnlyList<(string Profile, string Title)> SampleSet = new[]
    {
        ("balanced", "A - Previous mix (what you heard before)"),
        ("clear", "B - Clear"),
        ("duck", "C - Clear + ducking"),
        ("nightmode", "D - Night mode (Jellyfin)"),
        ("cinema", "E - Cinema (default: bass + leveling + ducking)"),
    };
}
