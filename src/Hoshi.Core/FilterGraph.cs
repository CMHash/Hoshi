namespace Hoshi.Core;

/// <summary>
/// The audio maths, ported 1:1 from build_filter_graph in hoshi.py.
/// Channels are addressed by INDEX (c0 FL, c1 FR, c2 FC, c3 LFE, c4/c5 surrounds),
/// never by name. Do not change the indexing without re-testing 5.1, 7.1 and 5.0.
/// </summary>
public static class FilterGraph
{
    public sealed record Result(string Graph, string Out20, string? Out21);

    /// <summary>Turns the source timestamps into real samples (silence for a late start or a gap) before any
    /// other filter. Needed because sidechaincompress (cinema, duck) counts its output time from zero.
    /// min_hard_comp: the default (0.1 s) would let smaller gaps add up to 100 ms of drift.</summary>
    public const string KeepTiming = "aresample=async=1:min_hard_comp=0.01:first_pts=0";

    public static Result Build(MixProfile p, string srcLabel, int ch, string prefix, double duckDepth, bool want21)
    {
        double C = p.Centre, F = p.Fronts, S = p.Surrounds, L = p.Lfe;
        string lfeMix = L != 0 ? $"+{Fmt.N(L)}*c3" : "";
        string P = prefix;
        var g = new List<string>();

        // 1) Normalise whatever the source is into 5.1.
        string f51 = $"[{P}f51]";
        string head = srcLabel + KeepTiming + ",";
        if (ch == 6)
            g.Add($"{head}anull{f51}");
        else if (ch == 8)
            g.Add($"{head}pan=5.1(side)|c0=c0|c1=c1|c2=c2|c3=c3|c4=0.707*c4+0.707*c6|c5=0.707*c5+0.707*c7{f51}");
        else
            g.Add($"{head}aformat=channel_layouts=5.1{f51}");

        // 2) Fan the 5.1 signal out to everything that needs it.
        var names = new List<string>();
        if (p.Duck) names.AddRange(new[] { "bed", "voice", "key" }); else names.Add("mix");
        if (want21) names.Add("lfe");
        var srcOf = new Dictionary<string, string>();
        if (names.Count == 1)
        {
            srcOf[names[0]] = f51;
        }
        else
        {
            foreach (var n in names) srcOf[n] = $"[{P}{n}_in]";
            g.Add($"{f51}asplit={names.Count}" + string.Concat(names.Select(n => srcOf[n])));
        }

        // 3) The stereo bus: centre-heavy matrix, optionally with ducking.
        if (!p.Duck)
        {
            g.Add($"{srcOf["mix"]}pan=stereo|FL={Fmt.N(C)}*c2+{Fmt.N(F)}*c0+{Fmt.N(S)}*c4{lfeMix}" +
                  $"|FR={Fmt.N(C)}*c2+{Fmt.N(F)}*c1+{Fmt.N(S)}*c5{lfeMix}[{P}bus0]");
        }
        else
        {
            // The "bed" (fronts + surrounds) is split in two: one copy is ducked by the voice,
            // the other is a constant floor. Their sum is 1.0 when nobody speaks and never
            // drops below the floor, so duckDepth is a hard limit.
            double floor = Math.Pow(10, -duckDepth / 20.0);
            g.Add($"{srcOf["bed"]}pan=stereo|FL={Fmt.N(F)}*c0+{Fmt.N(S)}*c4{lfeMix}|FR={Fmt.N(F)}*c1+{Fmt.N(S)}*c5{lfeMix}," +
                  $"asplit=2[{P}bedA][{P}bedB]");
            g.Add($"{srcOf["voice"]}pan=stereo|FL={Fmt.N(C)}*c2|FR={Fmt.N(C)}*c2[{P}voice]");
            g.Add($"{srcOf["key"]}pan=stereo|FL=c2|FR=c2,{Profiles.DuckKeyFilter}[{P}key]");
            g.Add($"[{P}bedA][{P}key]sidechaincompress=threshold={Fmt.N(Profiles.DuckThreshold)}" +
                  $":ratio={Profiles.DuckRatio}:attack=15:release=400:makeup=1," +
                  $"volume={Fmt.F4(1 - floor)}[{P}bedD]");
            g.Add($"[{P}bedB]volume={Fmt.F4(floor)}[{P}bedF]");
            g.Add($"[{P}bedD][{P}bedF][{P}voice]amerge=inputs=3," +
                  $"pan=stereo|FL=c0+c2+c4|FR=c1+c3+c5[{P}bus0]");
        }

        // 4) Squash the loudest peaks (if the profile asks), then the safety limiter.
        string comp = p.FirmCompressor ? Profiles.CompressorFirm : Profiles.Compressor;
        string chain = (p.Compress ? comp + "," : "") + Profiles.Limiter;
        if (want21)
        {
            g.Add($"[{P}bus0]{chain},asplit=2[{P}out20][{P}b21]");
            // LFE at the same scale as the fronts keeps the original bass-to-music balance.
            g.Add($"{srcOf["lfe"]}pan=mono|c0={Fmt.N(F)}*c3[{P}lfe]");
            g.Add($"[{P}b21][{P}lfe]join=inputs=2:channel_layout=2.1:map=0.0-FL|0.1-FR|1.0-LFE[{P}out21]");
            return new Result(string.Join(";", g), $"[{P}out20]", $"[{P}out21]");
        }
        g.Add($"[{P}bus0]{chain}[{P}out20]");
        return new Result(string.Join(";", g), $"[{P}out20]", null);
    }
}
