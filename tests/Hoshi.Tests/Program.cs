// Hoshi.Core test runner: no test framework (NuGet is not needed), just real ffmpeg and synthetic films.
// Usage: dotnet run --project tests/Hoshi.Tests [-- /path/to/py_ref.json]
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hoshi.Core;

var tools = new ToolPaths("ffmpeg", "ffprobe");
var probe = new MediaProbe(tools);
string root = Path.Combine(Path.GetTempPath(), "hoshi_tests_" + Environment.ProcessId);
Directory.CreateDirectory(root);
int pass = 0, fail = 0;
var failures = new List<string>();

void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  ok    {name}"); }
    else { fail++; failures.Add(name); Console.WriteLine($"  FAIL  {name}  {detail}"); }
}
void Section(string t) => Console.WriteLine($"\n== {t}");

string Dir(string name) { var d = Path.Combine(root, name); Directory.CreateDirectory(d); return d; }

(int Code, string Out, string Err) Exec(string exe, params string[] args)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (p.ExitCode, o.Result, e.Result);
}

// ---------- synthetic sources ----------
// Channel expressions: a sine per channel, noise bursts in the centre (stands in for speech),
// a 50 Hz tone in the LFE (stands in for bass). Index 2 is the centre and index 3 the LFE in 5.1/7.1/5.0.
string AudioExpr(int channels, double secs)
{
    var ex = new List<string>();
    for (int i = 0; i < channels; i++)
    {
        if (channels >= 5 && i == 2) ex.Add(@"(between(t\,2\,4))*(random(1)-0.5)*0.4");
        else if (channels >= 6 && i == 3) ex.Add("0.4*sin(2*PI*50*t)");
        else ex.Add($"0.1*sin(2*PI*{200 + 40 * i}*t)");
    }
    return string.Join("|", ex);
}
string LayoutFor(int ch) => ch switch { 1 => "mono", 2 => "stereo", 4 => "4.0", 5 => "5.0", 6 => "5.1", 8 => "7.1", _ => "stereo" };

string MakeSource(string path, int ch, double secs = 12, string? audioCodec = null, bool subtitle = false,
                  bool timecode = false, bool cover = false, string extraAudioTitle = "")
{
    string ext = Path.GetExtension(path).ToLowerInvariant();
    audioCodec ??= ext == ".mkv" ? "flac" : "aac";
    var args = new List<string> { "-y", "-v", "error",
        "-f", "lavfi", "-i", $"testsrc=s=320x180:d={secs}:r=24",
        "-f", "lavfi", "-i", $"aevalsrc={AudioExpr(ch, secs)}:s=48000:d={secs}:c={LayoutFor(ch)}" };
    int next = 2;
    int subIdx = -1, coverIdx = -1;
    if (subtitle)
    {
        string srt = Path.Combine(Path.GetDirectoryName(path)!, "sub.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nHello there\n");
        args.AddRange(new[] { "-i", srt }); subIdx = next++;
    }
    if (cover)
    {
        string jpg = Path.Combine(Path.GetDirectoryName(path)!, "cover.jpg");
        Exec("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", jpg);
        args.AddRange(new[] { "-i", jpg }); coverIdx = next++;
    }
    args.AddRange(new[] { "-map", "0:v", "-map", "1:a" });
    if (subIdx >= 0) args.AddRange(new[] { "-map", subIdx.ToString() });
    if (coverIdx >= 0) args.AddRange(new[] { "-map", coverIdx.ToString() });
    args.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-c:a", audioCodec });
    if (subIdx >= 0) args.AddRange(new[] { "-c:s", ext == ".mkv" ? "srt" : "mov_text" });
    if (coverIdx >= 0) args.AddRange(new[] { "-c:v:1", "mjpeg", "-disposition:v:1", "attached_pic" });
    if (timecode) args.AddRange(new[] { "-timecode", "01:00:00:00" });
    if (!string.IsNullOrEmpty(extraAudioTitle)) args.AddRange(new[] { "-metadata:s:a:0", "title=" + extraAudioTitle });
    args.Add(path);
    var r = Exec("ffmpeg", args.ToArray());
    if (r.Code != 0) throw new Exception("could not build test source " + path + ": " + r.Err);
    return path;
}

string Md5(string file, string map)
{
    var r = Exec("ffmpeg", "-v", "error", "-i", file, "-map", map, "-c", "copy", "-f", "md5", "-");
    return r.Out.Trim();
}
string FileHash(string f) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));

async Task<FileResult> Run(string path, Action<HoshiOptions>? tweak = null, RunReport? rep = null, CancellationToken ct = default, ProcessedState? st = null)
{
    var o = new HoshiOptions();
    tweak?.Invoke(o);
    var fp = new FileProcessor(tools, o, new RunMonitor(), rep ?? new RunReport(), st);
    return await fp.ProcessAsync(path, null, ct);
}
async Task<AudioInfo> Audio(string f) => (await probe.GetAudioInfoAsync(f, default))!;
IEnumerable<string> Leftovers(string dir) => Directory.GetFiles(dir, "*_tmp_stereo*");

// ====================================================================
Section("Fidelity: C# vs the ORIGINAL hoshi.py (filter graphs and full ffmpeg commands)");
string refPath = args.Length > 0 ? args[0] : "tests/ref/py_ref.json";
static string Norm(string s) => Regex.Replace(s, @"\d+\.\d+", m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)
    .ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture));
if (File.Exists(refPath))
{
    using var doc = JsonDocument.Parse(File.ReadAllText(refPath));
    int gOk = 0, gBad = 0;
    foreach (var g in doc.RootElement.GetProperty("graphs").EnumerateArray())
    {
        var prof = Profiles.Get(g.GetProperty("profile").GetString());
        int ch = g.GetProperty("ch").GetInt32();
        bool want21 = g.GetProperty("want21").GetBoolean();
        string prefix = g.TryGetProperty("prefix", out var pf) ? pf.GetString()! : "";
        string src = g.TryGetProperty("src", out var sr) ? sr.GetString()! : "[0:1]";
        double depth = g.TryGetProperty("depth", out var dp) ? dp.GetDouble() : 9.0;
        var r = FilterGraph.Build(prof, src, ch, prefix, depth, want21);
        if (Norm(r.Graph.Replace(FilterGraph.KeepTiming + ",", "")) == Norm(g.GetProperty("graph").GetString()!)) gOk++;
        else { gBad++; if (gBad <= 2) Console.WriteLine($"    graph differs: {prof.Name} ch={ch} 21={want21}\n     C#: {Norm(r.Graph)}\n     PY: {Norm(g.GetProperty("graph").GetString()!)}"); }
    }
    Check($"all {gOk + gBad} filter graphs identical to hoshi.py apart from KeepTiming", gBad == 0, $"{gBad} differ");

    int cOk = 0, cBad = 0;
    foreach (var c in doc.RootElement.GetProperty("cmds").EnumerateArray())
    {
        var prof = Profiles.Get(c.GetProperty("profile").GetString());
        var originals = c.GetProperty("set").GetString() == "plain"
            ? new List<AudioStream> { new(1, 6, "eng", "", false) }
            : new List<AudioStream> { new(1, 8, null, "", false), new(2, 2, "eng", "Commentary", false) };
        var subs = c.GetProperty("subs").EnumerateArray().Select(x => x.GetString()!).ToList();
        var cover = c.GetProperty("cover").EnumerateArray().Select(x => x.GetInt32()).ToList();
        var mine = CommandBuilder.BuildMix("in.mp4", c.GetProperty("out").GetString()!, originals, prof, 9.0, "eng", true, subs, cover);
        var py = c.GetProperty("cmd").EnumerateArray().Select(x => x.GetString()!).Skip(1).ToList();   // drop "ffmpeg"
        int tag = mine.FindIndex(a => a.StartsWith(BuildStamp.Tag + "="));
        if (tag > 0) mine = mine.Where((_, i) => i != tag && i != tag - 1).ToList();   // the stamp is new in the C# version
        bool same = mine.Count == py.Count && mine.Select(a => Norm(a.Replace(FilterGraph.KeepTiming + ",", ""))).SequenceEqual(py.Select(Norm));
        if (same) cOk++; else { cBad++; if (cBad <= 2) Console.WriteLine($"    cmd differs: {prof.Name}\n     C#: {string.Join(' ', mine.Select(Norm))}\n     PY: {string.Join(' ', py.Select(Norm))}"); }
    }
    Check($"all {cOk + cBad} mix command lines identical to hoshi.py apart from KeepTiming", cBad == 0, $"{cBad} differ");
}
else Console.WriteLine($"  (skipped: {refPath} not found; run tests/ref/dump_reference.py first)");

// ====================================================================
Section("Sync: the new tracks keep the original's timing");
{
    var d = Dir("sync");
    const int rate = 48000;
    // Short clicks in the centre channel at 2, 6 and 10 s.
    string clicks = "aevalsrc=0|0|0.5*(lt(abs(t-2)\\,0.005)+lt(abs(t-6)\\,0.005)+lt(abs(t-10)\\,0.005))|0|0|0:s=48000:d=12:c=5.1";
    // Sample positions of the clicks in one audio track, placed on the timeline by its timestamps.
    List<double> Clicks(string file, int track, int channels, int channel)
    {
        string raw = Path.Combine(d, "a.f32");
        Exec("ffmpeg", "-y", "-v", "error", "-i", file, "-map", $"0:a:{track}", "-af", "aresample=async=1:min_hard_comp=0.01:first_pts=0", "-f", "f32le", raw);
        var b = File.ReadAllBytes(raw);
        var hits = new List<double>();
        for (int i = 0; i < b.Length / (4 * channels); i++)
            if (Math.Abs(BitConverter.ToSingle(b, 4 * (i * channels + channel))) > 0.1)
            { hits.Add(i / (double)rate); i += rate; }
        return hits;
    }
    var cases = new (string Name, string Offset, string Filter)[]
    {
        ("normal", "0", "anull"),
        ("audio starts late", "0.5", "anull"),
        ("one long gap", "0", "asetnsamples=1024,asetpts=PTS+gte(T\\,4)/TB"),
        ("many small gaps", "0", "asetnsamples=1024,asetpts=PTS+0.05*(gte(T\\,3)+gte(T\\,4)+gte(T\\,5)+gte(T\\,7)+gte(T\\,8))/TB"),
    };
    foreach (var c in cases)
    {
        string src = Path.Combine(d, "src.mkv");
        var made = Exec("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=64x64:d=12:r=24", "-itsoffset", c.Offset,
                        "-f", "lavfi", "-i", clicks, "-map", "0:v", "-map", "1:a", "-af", c.Filter, "-c:v", "libx264", "-c:a", "pcm_f32le", src);
        if (made.Code != 0) { Check($"sync source: {c.Name}", false, made.Err); continue; }
        foreach (var p in Profiles.All)
        {
            string f = Path.Combine(d, "film.mkv");
            File.Copy(src, f, true);
            var res = await Run(f, o => o.Profile = p.Name);
            var orig = res.Status == FileStatus.Converted ? Clicks(f, 2, 6, 2) : new();
            foreach (var (label, track, ch) in new[] { ("2.0", 0, 2), ("2.1", 1, 3) })
            {
                var got = orig.Count == 3 ? Clicks(f, track, ch, 0) : new();
                bool ok = got.Count == 3 && got.Zip(orig).All(x => Math.Abs(x.First - x.Second) < 0.02);
                Check($"{c.Name}: {p.Name} {label} within 20 ms", ok,
                      string.Join(", ", got.Zip(orig).Select(x => $"{(x.First - x.Second) * 1000:F0} ms")));
            }
        }
    }
}

// ====================================================================
// ====================================================================
Section("Every profile x layout builds a graph ffmpeg accepts");
{
    var d = Dir("graphs");
    foreach (int ch in new[] { 6, 8, 5, 4 })
    {
        string f = MakeSource(Path.Combine(d, $"src{ch}.mkv"), ch, 3);
        foreach (var p in Profiles.All)
            foreach (bool w21 in new[] { true, false })
            {
                var r = FilterGraph.Build(p, "[0:1]", ch, "", 9.0, w21);
                var a = new List<string> { "-v", "error", "-i", f, "-filter_complex", r.Graph, "-map", r.Out20 };
                if (w21) { a.Add("-map"); a.Add(r.Out21!); }
                a.AddRange(new[] { "-f", "null", "-" });
                var e = Exec("ffmpeg", a.ToArray());
                Check($"{p.Name,-9} {ch}ch 2.1={w21}", e.Code == 0, e.Err.Split('\n').FirstOrDefault() ?? "");
            }
    }
}

// ====================================================================
Section("5.1 mkv: new tracks, order, defaults, original untouched");
{
    var d = Dir("mkv51");
    string f = MakeSource(Path.Combine(d, "film.mkv"), 6);
    string origMd5 = Md5(f, "0:a:0");
    var rep = new RunReport();
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    var res = await Run(f, rep: rep);
    Check("status Converted", res.Status == FileStatus.Converted, res.Status + " " + res.Message);
    Check("same file name kept", File.Exists(f) && res.FinalPath == f);
    var info = await Audio(f);
    Check("3 audio tracks 2ch / 3ch / 6ch", info.Streams.Select(s => s.Channels).SequenceEqual(new[] { 2, 3, 6 }), string.Join(",", info.Streams.Select(s => s.Channels)));
    Check("first two flagged generated", info.Streams[0].Generated && info.Streams[1].Generated && !info.Streams[2].Generated);
    Check("titles", info.Streams[0].Title == "Stereo 2.0 - cinema" && info.Streams[1].Title == "2.1 - cinema + bass" && info.Streams[2].Title == "Original 5.1",
          string.Join(" | ", info.Streams.Select(s => s.Title)));
    Check("marker tag = cinema", info.Marker == "cinema");
    Check("original track bit-identical", Md5(f, "0:a:2") == origMd5);
    var disp = Exec("ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream=disposition", "-of", "csv=p=0", "-show_entries", "stream_disposition=default", f);
    var defaults = Exec("ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream_disposition=default", "-of", "csv=p=0", f).Out.Trim().Split('\n');
    Check("only the 2.0 is default", defaults.SequenceEqual(new[] { "1", "0", "0" }), string.Join(",", defaults));
    Check("no temp file left", !Leftovers(d).Any());
    var dur = await probe.GetDurationSecondsAsync(f, default);
    Check("duration preserved", dur is > 11.5 and < 12.5, dur?.ToString());
    var lay = Exec("ffprobe", "-v", "error", "-select_streams", "a:1", "-show_entries", "stream=channel_layout,codec_name", "-of", "csv=p=0", f).Out.Trim();
    Check("2.1 is AC-3 with a real 2.1 layout", lay.Contains("ac3") && lay.Contains("2.1"), lay);
    if (!OperatingSystem.IsWindows())
        Check("file permissions (0640) kept on the replaced file", File.GetUnixFileMode(f) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead), File.GetUnixFileMode(f).ToString());

    var again = await Run(f);
    Check("re-run skips (already processed)", again.Status == FileStatus.AlreadyStereo, again.Status.ToString());

    string h1 = Md5(f, "0:a:2");
    var redo = await Run(f, o => { o.Redo = true; o.Profile = "clear"; });
    var info2 = await Audio(f);
    Check("redo converts", redo.Status == FileStatus.Converted, redo.Status + " " + redo.Message);
    Check("redo keeps exactly 3 tracks", info2.Streams.Count == 3, info2.Streams.Count.ToString());
    Check("redo switched profile (marker + titles)", info2.Marker == "clear" && info2.Streams[0].Title == "Stereo 2.0 - clear dialogue", info2.Marker + " " + info2.Streams[0].Title);
    Check("redo left the original bit-identical", Md5(f, "0:a:2") == h1 && h1 == origMd5);
}

// ====================================================================
Section("Redo resumes: build stamp, force, keep-original");
{
    var d = Dir("stamp");
    string f = MakeSource(Path.Combine(d, "film.mkv"), 6);
    await Run(f);
    Check("new file carries a stamp", BuildStamp.Parse((await Audio(f)).Build)?.Profile == "cinema");
    async Task<FileStatus> Redo(Action<HoshiOptions>? more = null) => (await Run(f, o => { o.Redo = true; more?.Invoke(o); })).Status;
    Check("redo skips an up-to-date file", await Redo() == FileStatus.AlreadyStereo);
    Check("new duck depth rebuilds", await Redo(o => o.DuckDepthDb = 12) == FileStatus.Converted);
    Check("then skips", await Redo(o => o.DuckDepthDb = 12) == FileStatus.AlreadyStereo);
    var cut = DateTime.UtcNow;
    Check("force rebuilds", await Redo(o => { o.DuckDepthDb = 12; o.RebuildBefore = cut; }) == FileStatus.Converted);
    Check("resumed force skips it", await Redo(o => { o.DuckDepthDb = 12; o.RebuildBefore = cut; }) == FileStatus.AlreadyStereo);
    foreach (var (prof, want) in new[] { ("clear", FileStatus.AlreadyStereo), ("cinema", FileStatus.Converted) })
    {
        await Run(f, o => { o.Redo = true; o.Profile = prof; o.RebuildBefore = DateTime.UtcNow; });
        var old = Path.Combine(d, "old.mkv");
        Exec("ffmpeg", "-y", "-v", "error", "-i", f, "-map", "0", "-c", "copy", "-metadata", "HOSHI_BUILD=", old);
        File.Move(old, f, true);
        Check($"unstamped {prof} file: {want}", await Redo(o => o.Profile = prof) == want);
    }
    var mp4 = MakeSource(Path.Combine(Dir("stampmp4"), "m.mp4"), 6);
    var r = await Run(mp4, o => o.RemuxToMkv = false);
    Check("mp4 keeps the stamp", BuildStamp.Parse((await Audio(r.FinalPath!)).Build) != null);

    var k = Dir("stampkeep");
    string src = MakeSource(Path.Combine(k, "k.mkv"), 6), copy = Path.Combine(k, "k_stereo.mkv");
    void Keep(HoshiOptions o) { o.KeepOriginalFile = true; }
    var h = Md5(src, "0:a:0");
    await Run(src, Keep);
    Check("keep: copy made", File.Exists(copy));
    Check("keep: second run does nothing", (await Run(src, Keep)).Status == FileStatus.AlreadyStereo);
    Check("keep: redo skips current copy", (await Run(src, o => { Keep(o); o.Redo = true; })).Status == FileStatus.AlreadyStereo);
    await Run(copy, o => { Keep(o); o.Redo = true; o.Profile = "clear"; });
    Check("keep: no _stereo_stereo", !File.Exists(Path.Combine(k, "k_stereo_stereo.mkv")));
    await Run(src, o => { Keep(o); o.Redo = true; o.Profile = "clear"; });
    Check("keep: redo updates the copy", (await Audio(copy)).Marker == "clear" && Md5(src, "0:a:0") == h && !Leftovers(k).Any());

    var mem = Path.Combine(d, "force.txt");
    var first = ForceRedo.Begin(mem, true);
    Check("force start time is remembered", ForceRedo.Begin(mem, true) == first);
    ForceRedo.Complete(mem);
    Check("and cleared when finished", !File.Exists(mem));
}

// ====================================================================
Section("2.1 track optional");
{
    var d = Dir("no21");
    string f = MakeSource(Path.Combine(d, "film.mkv"), 6);
    string om = Md5(f, "0:a:0");
    var res = await Run(f, o => o.Keep21Track = false);
    var info = await Audio(f);
    Check("Converted with 2.0 only", res.Status == FileStatus.Converted, res.Status + " " + res.Message);
    Check("tracks 2ch / 6ch", info.Streams.Select(s => s.Channels).SequenceEqual(new[] { 2, 6 }), string.Join(",", info.Streams.Select(s => s.Channels)));
    Check("original title applied at the right index", info.Streams[1].Title == "Original 5.1", info.Streams[1].Title);
    Check("original bit-identical", Md5(f, "0:a:1") == om);
    var defaults = Exec("ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream_disposition=default", "-of", "csv=p=0", f).Out.Trim().Split('\n');
    Check("2.0 default only", defaults.SequenceEqual(new[] { "1", "0" }));
    var redo = await Run(f, o => { o.Redo = true; o.Keep21Track = true; });
    var info2 = await Audio(f);
    Check("redo can add the 2.1 later", redo.Status == FileStatus.Converted && info2.Streams.Select(s => s.Channels).SequenceEqual(new[] { 2, 3, 6 }), string.Join(",", info2.Streams.Select(s => s.Channels)));
}

// ====================================================================
Section("Other layouts, stereo/mono, commentary track");
{
    var d = Dir("layouts");
    foreach (int ch in new[] { 8, 5, 4 })
    {
        string f = MakeSource(Path.Combine(d, $"l{ch}.mkv"), ch);
        var res = await Run(f);
        var info = await Audio(f);
        Check($"{ch}ch source converted, 2/3/{ch}", res.Status == FileStatus.Converted && info.Streams.Select(s => s.Channels).SequenceEqual(new[] { 2, 3, ch }), res.Status + " " + res.Message + " " + string.Join(",", info.Streams.Select(s => s.Channels)));
    }
    foreach (int ch in new[] { 2, 1 })
    {
        string f = MakeSource(Path.Combine(d, $"s{ch}.mkv"), ch);
        string h = FileHash(f);
        var res = await Run(f);
        Check($"{ch}ch left alone", res.Status == FileStatus.AlreadyStereo && FileHash(f) == h, res.Status.ToString());
    }
    string c = MakeSource(Path.Combine(d, "commentary.mkv"), 6, extraAudioTitle: "Commentary");
    await Run(c);
    var ci = await Audio(c);
    Check("titled original keeps its title", ci.Streams[2].Title == "Commentary", ci.Streams[2].Title);
}

// ====================================================================
Section("Safety: damaged file, dry run, keep original, disk space, cancellation");
{
    var d = Dir("safety");
    string good = MakeSource(Path.Combine(d, "good.mkv"), 6, 30);
    string bad = Path.Combine(d, "bad.mkv");
    var bytes = File.ReadAllBytes(good);
    File.WriteAllBytes(bad, bytes.Take(bytes.Length / 3).ToArray());
    string hb = FileHash(bad);
    var rb = await Run(bad);
    Check("truncated file not replaced", FileHash(bad) == hb && rb.Status is FileStatus.Error or FileStatus.Skipped, rb.Status + " " + rb.Message);
    Check("no temp left after damaged file", !Leftovers(d).Any());

    string dry = MakeSource(Path.Combine(d, "dry.mkv"), 6);
    string hd = FileHash(dry);
    var rd = await Run(dry, o => o.DryRun = true);
    Check("dry run reports WouldConvert, changes nothing", rd.Status == FileStatus.WouldConvert && FileHash(dry) == hd && !Leftovers(d).Any());

    string keep = MakeSource(Path.Combine(d, "keep.mkv"), 6);
    string hk = FileHash(keep);
    var rk = await Run(keep, o => o.KeepOriginalFile = true);
    string kc = Path.Combine(d, "keep_stereo.mkv");
    Check("keep-original: original untouched, _stereo written", FileHash(keep) == hk && File.Exists(kc) && rk.FinalPath == kc, rk.Status + " " + rk.Message);
    Check("keep-original copy has 3 tracks", (await Audio(kc)).Streams.Count == 3);

    string full = MakeSource(Path.Combine(d, "full.mkv"), 6);
    string hf = FileHash(full);
    var rfull = await Run(full, o => o.FreeSpaceHeadroomBytes = long.MaxValue / 4);
    Check("not enough disk space: refused, original intact", rfull.Status == FileStatus.Error && (rfull.Message ?? "").Contains("free disk space") && FileHash(full) == hf, rfull.Status + " " + rfull.Message);

    string canc = MakeSource(Path.Combine(d, "cancel.mkv"), 6, 400);
    string hc = FileHash(canc);
    using (var cts = new CancellationTokenSource())
    {
        var task = Run(canc, ct: cts.Token);
        await Task.Delay(1500);
        cts.Cancel();
        var rc = await task;
        Check("cancel: status Cancelled", rc.Status == FileStatus.Cancelled, rc.Status.ToString());
        Check("cancel: original intact, temp removed", FileHash(canc) == hc && !Leftovers(d).Any());
    }
    var pre = new CancellationTokenSource(); pre.Cancel();
    var rp = await Run(canc, ct: pre.Token);
    Check("pre-cancelled token returns Cancelled", rp.Status == FileStatus.Cancelled, rp.Status.ToString());
    var repC = new RunReport();
    string mp4c = MakeSource(Path.Combine(d, "cancelmp4.mp4"), 2);
    var rpm = await Run(mp4c, rep: repC, ct: pre.Token);
    Check("cancelling never lands a file on the not-remuxed list", rpm.Status == FileStatus.Cancelled && repC.NotRemuxedList().Count == 0, rpm.Status.ToString());
}

// ====================================================================
Section("MP4 -> MKV remux");
{
    var d = Dir("mp4");
    // 5.1 mp4 with text subtitles and a timecode track: mix + remux in one pass
    string a = MakeSource(Path.Combine(d, "surround.mp4"), 6, subtitle: true, timecode: true);
    var srcSummary = await probe.GetStreamSummaryAsync(a, default);
    bool hadData = srcSummary!.Any(s => s.Type == "data");
    var rep = new RunReport();
    var ra = await Run(a, rep: rep);
    string am = Path.Combine(d, "surround.mkv");
    Check("surround mp4 -> mkv with new audio", ra.Status == FileStatus.Converted && File.Exists(am) && !File.Exists(a), ra.Status + " " + ra.Message);
    var asum = await probe.GetStreamSummaryAsync(am, default);
    Check("subtitles converted to SRT", asum!.Any(s => s.Type == "subtitle" && s.Codec == "subrip"), string.Join(",", asum!.Select(s => s.Type + ":" + s.Codec)));
    Check("no data track in mkv", asum!.All(s => s.Type != "data"));
    Check("readout notes mention conversion" + (hadData ? " and dropped data" : ""), rep.NotesList().Any(n => n.Reason.Contains("SRT")) && (!hadData || rep.NotesList().Any(n => n.Reason.Contains("data"))), string.Join("; ", rep.NotesList().Select(n => n.Reason)));
    Check("renamed counted", rep.RenamedCount() == 1);
    Check("mkv has 2/3/6 tracks", (await Audio(am)).Streams.Select(s => s.Channels).SequenceEqual(new[] { 2, 3, 6 }));

    // stereo mp4: remux only
    string b = MakeSource(Path.Combine(d, "plain.mp4"), 2);
    var rb = await Run(b);
    Check("stereo mp4 remuxed only", rb.Status == FileStatus.Remuxed && File.Exists(Path.Combine(d, "plain.mkv")) && !File.Exists(b), rb.Status + " " + rb.Message);

    // name clash
    string cc = MakeSource(Path.Combine(d, "clash.mp4"), 2);
    MakeSource(Path.Combine(d, "clash.mkv"), 2);
    string hcl = FileHash(cc);
    var rep2 = new RunReport();
    var rcl = await Run(cc, rep: rep2);
    Check("name clash: NotRemuxed and untouched", rcl.Status == FileStatus.NotRemuxed && FileHash(cc) == hcl && rep2.NotRemuxedList().Count == 1, rcl.Status + " " + rcl.Message);

    // cover art
    string cv = MakeSource(Path.Combine(d, "cover.mp4"), 2, cover: true);
    var rep3 = new RunReport();
    var rcv = await Run(cv, rep: rep3);
    var cvs = await probe.GetStreamSummaryAsync(Path.Combine(d, "cover.mkv"), default);
    Check("cover art dropped, one video track", rcv.Status == FileStatus.Remuxed && cvs != null && cvs.Count(s => s.Type == "video") == 1 && rep3.NotesList().Any(n => n.Reason.Contains("cover")), rcv.Status + " " + rcv.Message);

    // already-processed mp4 (tags dropped by mp4): remux restores tags and titles
    string pm = MakeSource(Path.Combine(d, "again.mp4"), 6);
    var r1 = await Run(pm, o => o.RemuxToMkv = false);     // mix, stays mp4
    Check("mix inside mp4 (no remux) works", r1.Status == FileStatus.Converted && File.Exists(pm), r1.Status + " " + r1.Message);
    var mp4info = await Audio(pm);
    Check("mp4 layout fallback finds generated tracks", mp4info.Streams[0].Generated && mp4info.Streams[1].Generated && !mp4info.Streams[2].Generated, string.Join(",", mp4info.Streams.Select(s => s.Generated)));
    var r2 = await Run(pm);                                  // now remux to mkv
    var ai = await Audio(Path.Combine(d, "again.mkv"));
    Check("already-processed mp4 remuxed, tags and titles restored", r2.Status == FileStatus.Remuxed && ai.Streams[0].Generated && ai.Streams[0].Title.StartsWith("Stereo 2.0 - ") && ai.Streams[2].Title == "Original 5.1",
          r2.Status + " " + string.Join(" | ", ai.Streams.Select(s => s.Title)));

    // .mov with keep-original
    string mv = MakeSource(Path.Combine(d, "clip.mov"), 6);
    string hmv = FileHash(mv);
    var rmv = await Run(mv, o => o.KeepOriginalFile = true);
    Check(".mov keep-original: _stereo.mkv written, original stays", File.Exists(Path.Combine(d, "clip_stereo.mkv")) && FileHash(mv) == hmv, rmv.Status + " " + rmv.Message);

    // truncated mp4
    string tg = MakeSource(Path.Combine(d, "trunc_src.mp4"), 6, 30);
    var tb = File.ReadAllBytes(tg);
    string tp = Path.Combine(d, "trunc.mp4");
    File.WriteAllBytes(tp, tb.Take(tb.Length / 3).ToArray());
    string ht = FileHash(tp);
    var rep4 = new RunReport();
    var rt = await Run(tp, rep: rep4);
    Check("truncated mp4 left untouched and listed", FileHash(tp) == ht && rt.Status is FileStatus.NotRemuxed or FileStatus.Error or FileStatus.Skipped && rep4.NotRemuxedList().Count == 1, rt.Status + " " + rt.Message);

    // remux off: mp4 stays mp4
    string off = MakeSource(Path.Combine(d, "off.mp4"), 2);
    var roff = await Run(off, o => o.RemuxToMkv = false);
    Check("RemuxToMkv=false leaves a stereo mp4 alone", roff.Status == FileStatus.AlreadyStereo && File.Exists(off));
}

// ====================================================================
Section("Whole-library run, scanner, sample clip, state file");
{
    var d = Dir("library");
    Directory.CreateDirectory(Path.Combine(d, "sub"));
    MakeSource(Path.Combine(d, "a.mkv"), 6);
    MakeSource(Path.Combine(d, "sub", "b.mkv"), 2);
    MakeSource(Path.Combine(d, "sub", "c.mp4"), 6);
    File.WriteAllText(Path.Combine(d, "leftover_tmp_stereo.mkv"), "x");
    File.WriteAllText(Path.Combine(d, "clip_SAMPLE.mkv"), "x");
    File.WriteAllText(Path.Combine(d, "notes.txt"), "x");
    var found = Scanner.Find(new[] { d, Path.Combine(d, "sub") }, new HashSet<string>(HoshiOptions.DefaultExtensions));
    Check("scanner: 3 videos, ignores tmp/_SAMPLE/txt and overlapping roots", found.Count == 3, string.Join(",", found.Select(Path.GetFileName)));

    var st = new ProcessedState(Path.Combine(d, "state.json"));
    var mon = new RunMonitor();
    var opts = new HoshiOptions { Workers = 2 };
    var runner = new LibraryRunner(tools, opts, st, mon);
    var prog = new List<double>();
    var summary = await runner.RunAsync(new[] { d }, "test", default, new Progress<double>(p => { lock (prog) prog.Add(p); }));
    await Task.Delay(100);
    Check("summary counts: 1 converted (mkv) + 1 converted (mp4 mix), 1 already stereo", summary.Scanned == 3 && summary.Rows.Sum(r => r.Count) == 3, string.Join("; ", summary.Rows.Select(r => r.Count + " " + r.Label)));
    Check("mp4 became mkv in the library", File.Exists(Path.Combine(d, "sub", "c.mkv")) && !File.Exists(Path.Combine(d, "sub", "c.mp4")));
    Check("log entry lines present", summary.Lines.Any(l => l.StartsWith("Scanned 3")) && summary.RenamedCount == 1 && summary.Lines.Any(l => l.Contains("rescan")), string.Join(" / ", summary.Lines));
    var snap = mon.Snapshot();
    Check("monitor finished: not running, 3/3 done, 100%", !snap.Running && snap.Done == 3 && snap.Total == 3);
    Check("progress reported and ends at 100", prog.Count > 0 && prog.Max() >= 99.9, prog.Count + " reports, max " + (prog.Count > 0 ? prog.Max() : 0));
    Check("state file written (python-compatible shape)", File.Exists(Path.Combine(d, "state.json")) && File.ReadAllText(Path.Combine(d, "state.json")).Contains("\"size\""));
    var second = await new LibraryRunner(tools, new HoshiOptions(), st, new RunMonitor()).RunAsync(new[] { d }, "test", default);
    Check("second run does nothing new", second.Rows.All(r => r.Label.StartsWith("Already")) , string.Join("; ", second.Rows.Select(r => r.Count + " " + r.Label)));

    var dryMon = new RunMonitor();
    var dry = await new LibraryRunner(tools, new HoshiOptions { DryRun = true, Redo = true, Profile = "clear" }, st, dryMon).RunAsync(new[] { d }, "test", default);
    Check("dry-run redo reports WouldConvert and changes nothing", dry.DryRun && dry.Rows.Any(r => r.Label.Contains("Would process")) && dry.Bottom.StartsWith("SIMULATION"));

    // cancellation of a whole run
    var big = Dir("bigrun");
    MakeSource(Path.Combine(big, "x.mkv"), 6, 400);
    string hx = FileHash(Path.Combine(big, "x.mkv"));
    using var cts = new CancellationTokenSource();
    var t = new LibraryRunner(tools, new HoshiOptions(), null, new RunMonitor()).RunAsync(new[] { big }, "test", cts.Token);
    await Task.Delay(1500); cts.Cancel();
    var cs = await t;
    Check("cancelled run: summary says cancelled, file intact, no temp", cs.Cancelled && FileHash(Path.Combine(big, "x.mkv")) == hx && !Leftovers(big).Any());

    // sample
    var sd = Dir("sample");
    string src = MakeSource(Path.Combine(sd, "movie.mkv"), 6, 30);
    var sr = await SampleBuilder.BuildAsync(tools, src, Path.Combine(sd, "out"), "00:00:05", 10, 9.0, "eng", default);
    Check("sample clip built", sr.Path != null && File.Exists(sr.Path), sr.Error);
    if (sr.Path != null)
    {
        var si = await Audio(sr.Path);
        Check("sample: 6 tracks A-F (5 stereo mixes + original 6ch)", si.Streams.Count == 6 && si.Streams.Take(5).All(s => s.Channels == 2) && si.Streams[5].Channels == 6, string.Join(",", si.Streams.Select(s => s.Channels)));
        Check("sample titles", si.Streams[0].Title.StartsWith("A - ") && si.Streams[4].Title.StartsWith("E - ") && si.Streams[5].Title.StartsWith("F - "));
        Check("sample: B is default", Exec("ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream_disposition=default", "-of", "csv=p=0", sr.Path).Out.Trim().Split('\n').SequenceEqual(new[] { "0", "1", "0", "0", "0", "0" }));
    }
    var badStart = await SampleBuilder.BuildAsync(tools, src, Path.Combine(sd, "out"), "1; rm -rf", 10, 9.0, "eng", default);
    Check("sample rejects a bad start time", badStart.Path == null && badStart.Error != null);
    var stereoSample = await SampleBuilder.BuildAsync(tools, Path.Combine(d, "sub", "b.mkv"), Path.Combine(sd, "out"), "0", 10, 9.0, "eng", default);
    Check("sample refuses a stereo source politely", stereoSample.Path == null && (stereoSample.Error ?? "").Contains("nothing to compare"));
}

// ====================================================================
Section("Default track and subtitle flags: planner (pure logic)");
{
    var g2 = new AudioStream(0, 2, "eng", "Stereo 2.0 - cinema", true, true);
    var g3 = new AudioStream(1, 3, "eng", "2.1 - cinema + bass", true);
    var o6 = new AudioStream(2, 6, "eng", "Original 5.1", false);
    var full = new List<AudioStream> { g2, g3, o6 };
    var no21 = new List<AudioStream> { g2, o6 };
    Check("choose: stereo / 2.1 / original on 2.0+2.1+5.1 = 0 / 1 / 2",
        FlagPlanner.ChooseDefaultAudio(full, DefaultAudioChoice.Stereo) == 0 && FlagPlanner.ChooseDefaultAudio(full, DefaultAudioChoice.Stereo21) == 1 && FlagPlanner.ChooseDefaultAudio(full, DefaultAudioChoice.Original) == 2);
    Check("choose: 2.1 falls back to the 2.0 when the file has no 2.1", FlagPlanner.ChooseDefaultAudio(no21, DefaultAudioChoice.Stereo21) == 0);
    Check("choose: original on 2.0+5.1 = 1", FlagPlanner.ChooseDefaultAudio(no21, DefaultAudioChoice.Original) == 1);
    Check("choose: nothing to pick without generated tracks", FlagPlanner.ChooseDefaultAudio(new List<AudioStream> { o6 }, DefaultAudioChoice.Stereo) == null);
    Check("output index for a fresh mix", FlagPlanner.DefaultOutputIndex(DefaultAudioChoice.Stereo, true) == 0 && FlagPlanner.DefaultOutputIndex(DefaultAudioChoice.Stereo21, true) == 1
        && FlagPlanner.DefaultOutputIndex(DefaultAudioChoice.Stereo21, false) == 0 && FlagPlanner.DefaultOutputIndex(DefaultAudioChoice.Original, true) == 2 && FlagPlanner.DefaultOutputIndex(DefaultAudioChoice.Original, false) == 1);

    var none = new List<SubtitleStream>();
    var p0 = FlagPlanner.Plan(full, none, new HoshiOptions());
    Check("default settings: a file already like Hoshi's needs no change", p0.IsEmpty, p0.Text);
    var p1 = FlagPlanner.Plan(full, none, new HoshiOptions { DefaultAudio = DefaultAudioChoice.Original });
    Check("original as default: 2.0 loses it, original gains it, nothing else",
        p1.Changes.Count == 2 && p1.Changes.Contains(new FlagChange('a', 0, "default", false)) && p1.Changes.Contains(new FlagChange('a', 2, "default", true)), p1.Text);
    var plain = new List<AudioStream> { o6 };
    Check("audio flags of a file Hoshi never touched are left alone", FlagPlanner.Plan(plain, none, new HoshiOptions { DefaultAudio = DefaultAudioChoice.Original }).IsEmpty);

    var subs = new List<SubtitleStream> { new(0, true, false), new(1, false, true), new(2, true, true), new(3, false, false) };
    var ps = FlagPlanner.Plan(plain, subs, new HoshiOptions { ClearDefaultSubtitles = true });
    Check("subtitles: only the plain default track is switched off, forced ones kept",
        ps.Changes.Count == 1 && ps.Changes[0] == new FlagChange('s', 0, "default", false), string.Join(";", ps.Changes));
    var pf = FlagPlanner.Plan(plain, subs, new HoshiOptions { ClearDefaultSubtitles = true, ClearForcedSubtitles = true });
    Check("subtitles + forced: default and forced flags cleared where set",
        pf.Changes.Count == 4 && pf.Changes.Contains(new FlagChange('s', 2, "default", false)) && pf.Changes.Contains(new FlagChange('s', 2, "forced", false)) && pf.Changes.Contains(new FlagChange('s', 1, "forced", false)), string.Join(";", pf.Changes));
    Check("setting off: subtitles never touched", FlagPlanner.Plan(plain, subs, new HoshiOptions()).IsEmpty);
    Check("forced option alone does nothing", FlagPlanner.Plan(plain, subs, new HoshiOptions { ClearForcedSubtitles = true }).IsEmpty);
    Check("setting text parses", HoshiOptions.ParseDefaultAudio("original") == DefaultAudioChoice.Original && HoshiOptions.ParseDefaultAudio("stereo21") == DefaultAudioChoice.Stereo21
        && HoshiOptions.ParseDefaultAudio("stereo") == DefaultAudioChoice.Stereo && HoshiOptions.ParseDefaultAudio(null) == DefaultAudioChoice.Stereo && HoshiOptions.ParseDefaultAudio("nonsense") == DefaultAudioChoice.Stereo);
    var mkvArgs = FlagTools.MkvPropEditArgs("/x/f.mkv", p1);
    Check("mkvpropedit arguments (tracks count from 1)", string.Join(' ', mkvArgs) == "/x/f.mkv --edit track:a1 --set flag-default=0 --edit track:a3 --set flag-default=1", string.Join(' ', mkvArgs));
    var cmdSub = CommandBuilder.BuildFlagCopy("in.mkv", "out.mkv", pf);
    Check("ffmpeg flag copy uses relative flags and the passthrough muxer mode",
        string.Join(' ', cmdSub).Contains("-disposition:s:2 -default-forced") && string.Join(' ', cmdSub).Contains("-default_mode passthrough") && string.Join(' ', cmdSub).Contains("-map 0 -c copy"), string.Join(' ', cmdSub));
}

// ====================================================================
Section("Default track and subtitle flags: new mixes");
string? mkvprop = FlagTools.FindMkvPropEdit(null);
var toolsMkv = new ToolPaths("ffmpeg", "ffprobe", mkvprop);
async Task<FileResult> RunT(ToolPaths t, string path, Action<HoshiOptions>? tweak = null, RunReport? rep = null, ProcessedState? st = null)
{
    var o = new HoshiOptions(); tweak?.Invoke(o);
    return await new FileProcessor(t, o, new RunMonitor(), rep ?? new RunReport(), st).ProcessAsync(path, null, default);
}
// ffprobe's csv writer adds a stray trailing comma for some tracks (AC-3 in mp4), so only the real fields are kept.
string[] AudioDefaults(string f) => Exec("ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream_disposition=default", "-of", "csv=p=0", f).Out
    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')[0].Trim()).ToArray();
string[] SubFlags(string f) => Exec("ffprobe", "-v", "error", "-select_streams", "s", "-show_entries", "stream_disposition=default,forced", "-of", "csv=p=0", f).Out
    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => { var p = l.Split(','); return p[0].Trim() + "," + p[1].Trim(); }).ToArray();
int Chapters(string f) => Exec("ffprobe", "-v", "error", "-show_chapters", "-show_entries", "chapter=id", "-of", "csv=p=0", f).Out.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
int Attachments(string f) => Exec("ffprobe", "-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", f).Out.Split('\n').Count(l => l.Trim() == "attachment");

// A film with every kind of extra a real file has: subtitles with chosen flags, chapters and an attached font.
string MakeRich(string path, int ch, params string[] subDisp)
{
    var dir = Path.GetDirectoryName(path)!;
    var a = new List<string> { "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=320x180:d=12:r=24",
        "-f", "lavfi", "-i", $"aevalsrc={AudioExpr(ch, 12)}:s=48000:d=12:c={LayoutFor(ch)}" };
    int next = 2; var subIdx = new List<int>();
    for (int i = 0; i < subDisp.Length; i++)
    {
        string srt = Path.Combine(dir, $"s{i}.srt");
        File.WriteAllText(srt, $"1\n00:00:01,000 --> 00:00:03,000\nLine {i}\n");
        a.AddRange(new[] { "-i", srt }); subIdx.Add(next++);
    }
    string meta = Path.Combine(dir, "chapters.txt");
    File.WriteAllText(meta, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=6000\ntitle=One\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=6000\nEND=12000\ntitle=Two\n");
    a.AddRange(new[] { "-i", meta }); int metaIdx = next++;
    string font = Path.Combine(dir, "font.ttf"); File.WriteAllBytes(font, new byte[2048]);
    a.AddRange(new[] { "-map", "0:v", "-map", "1:a" });
    foreach (var i in subIdx) a.AddRange(new[] { "-map", i.ToString() });
    a.AddRange(new[] { "-map_chapters", metaIdx.ToString(), "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "flac", "-c:s", "srt" });
    for (int i = 0; i < subDisp.Length; i++) a.AddRange(new[] { $"-disposition:s:{i}", subDisp[i] });
    a.AddRange(new[] { "-attach", font, "-metadata:s:t:0", "mimetype=application/x-truetype-font", path });
    var r = Exec("ffmpeg", a.ToArray());
    if (r.Code != 0) throw new Exception("could not build rich test source: " + r.Err);
    return path;
}
string[] Fingerprint(string f, int nAudio, int nSubs)
{
    var l = new List<string> { Md5(f, "0:v:0") };
    for (int i = 0; i < nAudio; i++) l.Add(Md5(f, $"0:a:{i}"));
    for (int i = 0; i < nSubs; i++) l.Add(Md5(f, $"0:s:{i}"));
    return l.ToArray();
}

{
    var d = Dir("flagmix");
    foreach (var (label, choice, want21, expect) in new[] {
        ("stereo (the default)", DefaultAudioChoice.Stereo, true, "1,0,0"),
        ("2.1", DefaultAudioChoice.Stereo21, true, "0,1,0"),
        ("original", DefaultAudioChoice.Original, true, "0,0,1"),
        ("2.1 asked but no 2.1 built: falls back to the 2.0", DefaultAudioChoice.Stereo21, false, "1,0"),
        ("original, no 2.1 built", DefaultAudioChoice.Original, false, "0,1") })
    {
        string f = MakeSource(Path.Combine(d, $"film_{choice}_{want21}.mkv"), 6);
        string om = Md5(f, "0:a:0");
        var res = await Run(f, o => { o.DefaultAudio = choice; o.Keep21Track = want21; });
        Check($"new mix, default = {label}: flags {expect}", res.Status == FileStatus.Converted && string.Join(",", AudioDefaults(f)) == expect, res.Status + " " + res.Message + " got " + string.Join(",", AudioDefaults(f)));
        Check($"  original still bit-identical ({choice}, 2.1={want21})", Md5(f, $"0:a:{(want21 ? 2 : 1)}") == om);
    }

    string sf = MakeRich(Path.Combine(d, "subs.mkv"), 6, "default", "forced");
    Check("test source: sub 1 default, sub 2 forced", string.Join("|", SubFlags(sf)) == "1,0|0,1", string.Join("|", SubFlags(sf)));
    string sm0 = Md5(sf, "0:s:0"), sm1 = Md5(sf, "0:s:1");
    var rs = await Run(sf, o => o.ClearDefaultSubtitles = true);
    Check("mix + subtitles off: default cleared, forced kept", rs.Status == FileStatus.Converted && string.Join("|", SubFlags(sf)) == "0,0|0,1", rs.Status + " " + rs.Message + " " + string.Join("|", SubFlags(sf)));
    Check("  both subtitle tracks and their text intact", Md5(sf, "0:s:0") == sm0 && Md5(sf, "0:s:1") == sm1);
    Check("  chapters and attachment intact", Chapters(sf) == 2 && Attachments(sf) == 1, $"{Chapters(sf)} chapters, {Attachments(sf)} attachments");
    Check("  audio default still the 2.0", string.Join(",", AudioDefaults(sf)) == "1,0,0");

    string sf2 = MakeRich(Path.Combine(d, "subs2.mkv"), 6, "default+forced", "forced");
    var rs2 = await Run(sf2, o => { o.ClearDefaultSubtitles = true; o.ClearForcedSubtitles = true; });
    Check("mix + subtitles off + forced too: nothing flagged", rs2.Status == FileStatus.Converted && string.Join("|", SubFlags(sf2)) == "0,0|0,0", string.Join("|", SubFlags(sf2)));
    string sf3 = MakeRich(Path.Combine(d, "subs3.mkv"), 6, "default+forced");
    await Run(sf3, o => o.ClearDefaultSubtitles = true);
    Check("a default+forced track is kept when forced is not included", string.Join("|", SubFlags(sf3)) == "1,1", string.Join("|", SubFlags(sf3)));
    string sf4 = MakeRich(Path.Combine(d, "subs4.mkv"), 6, "default");
    await Run(sf4);
    Check("setting off: a default subtitle stays default (nothing changes by itself)", string.Join("|", SubFlags(sf4)) == "1,0", string.Join("|", SubFlags(sf4)));
}

// ====================================================================
Section("Default track and subtitle flags: files that are already processed (no redo)");
foreach (var (variant, t) in new[] { ("mkvpropedit", toolsMkv), ("ffmpeg copy", tools) })
{
    if (variant == "mkvpropedit" && mkvprop == null) { Console.WriteLine("  (skipped: mkvpropedit not installed)"); continue; }
    var d = Dir("flagfix_" + variant.Replace(' ', '_'));
    string f = MakeRich(Path.Combine(d, "film.mkv"), 6, "default", "forced");
    string statePath = Path.Combine(d, "state.json");
    var st = new ProcessedState(statePath);
    var first = await RunT(t, f, st: st);            // an ordinary first run with the default settings
    Check($"[{variant}] first run converts as before", first.Status == FileStatus.Converted && string.Join(",", AudioDefaults(f)) == "1,0,0" && string.Join("|", SubFlags(f)) == "1,0|0,1", first.Status + " " + first.Message);
    var before = Fingerprint(f, 3, 2);
    string hBefore = FileHash(f);

    var sim = await RunT(t, f, o => { o.DefaultAudio = DefaultAudioChoice.Original; o.ClearDefaultSubtitles = true; o.DryRun = true; }, st: st);
    Check($"[{variant}] simulate: would correct flags, file unchanged", sim.Status == FileStatus.WouldFixFlags && FileHash(f) == hBefore, sim.Status + " " + sim.Message);

    var inf0 = await Audio(f);
    var fixd = await RunT(t, f, o => { o.DefaultAudio = DefaultAudioChoice.Original; o.ClearDefaultSubtitles = true; }, st: st);
    Check($"[{variant}] flags corrected without a redo", fixd.Status == FileStatus.FlagsFixed, fixd.Status + " " + fixd.Message);
    Check($"[{variant}] original is now the default audio", string.Join(",", AudioDefaults(f)) == "0,0,1", string.Join(",", AudioDefaults(f)));
    Check($"[{variant}] subtitles off by default, forced kept", string.Join("|", SubFlags(f)) == "0,0|0,1", string.Join("|", SubFlags(f)));
    Check($"[{variant}] video, all 3 audio tracks and both subtitle tracks bit-identical", Fingerprint(f, 3, 2).SequenceEqual(before));
    Check($"[{variant}] chapters and attachment kept", Chapters(f) == 2 && Attachments(f) == 1, $"{Chapters(f)} / {Attachments(f)}");
    var inf1 = await Audio(f);
    Check($"[{variant}] Hoshi's tracks, titles and marker still recognised", inf1.Marker == inf0.Marker && inf1.Streams.Select(x => x.Generated).SequenceEqual(inf0.Streams.Select(x => x.Generated))
        && inf1.Streams.Select(x => x.Title).SequenceEqual(inf0.Streams.Select(x => x.Title)), inf1.Marker + " " + string.Join("|", inf1.Streams.Select(x => x.Title)));
    var dur = await probe.GetDurationSecondsAsync(f, default);
    Check($"[{variant}] duration preserved", dur is > 11.5 and < 12.5);
    Check($"[{variant}] no temp file left", !Leftovers(d).Any());
    Check($"[{variant}] 'already done' memory still matches the new file", st.IsDone(f) && st.ModeOf(f) == "cinema", st.ModeOf(f) ?? "null");
    var again = await RunT(t, f, o => { o.DefaultAudio = DefaultAudioChoice.Original; o.ClearDefaultSubtitles = true; }, st: st);
    Check($"[{variant}] next run finds nothing to do", again.Status == FileStatus.AlreadyStereo, again.Status.ToString());
    var back = await RunT(t, f, st: st);
    Check($"[{variant}] choosing 2.0 again puts the flag back", back.Status == FileStatus.FlagsFixed && string.Join(",", AudioDefaults(f)) == "1,0,0", back.Status + " " + string.Join(",", AudioDefaults(f)));
    var viaTwo1 = await RunT(t, f, o => o.DefaultAudio = DefaultAudioChoice.Stereo21, st: st);
    Check($"[{variant}] 2.1 as default", viaTwo1.Status == FileStatus.FlagsFixed && string.Join(",", AudioDefaults(f)) == "0,1,0", string.Join(",", AudioDefaults(f)));
    Check($"[{variant}] audio still identical after three flips", Fingerprint(f, 3, 2).SequenceEqual(before));
}

// ====================================================================
Section("Default track and subtitle flags: stereo-only files and safety rules");
foreach (var (variant, t) in new[] { ("mkvpropedit", toolsMkv), ("ffmpeg copy", tools) })
{
    if (variant == "mkvpropedit" && mkvprop == null) continue;
    var d = Dir("flagstereo_" + variant.Replace(' ', '_'));
    string f = MakeRich(Path.Combine(d, "stereo.mkv"), 2, "default", "default+forced");
    string h = FileHash(f);
    var off = await RunT(t, f);
    Check($"[{variant}] setting off: a stereo file is not touched", off.Status == FileStatus.AlreadyStereo && FileHash(f) == h, off.Status.ToString());
    var fb = Fingerprint(f, 1, 2);
    string audioBefore = string.Join(",", AudioDefaults(f));
    var on = await RunT(t, f, o => o.ClearDefaultSubtitles = true);
    Check($"[{variant}] setting on: stereo file's default subtitle switched off", on.Status == FileStatus.FlagsFixed && string.Join("|", SubFlags(f)) == "0,0|1,1", on.Status + " " + string.Join("|", SubFlags(f)));
    Check($"[{variant}] audio and subtitles untouched", Fingerprint(f, 1, 2).SequenceEqual(fb) && Chapters(f) == 2 && Attachments(f) == 1);
    Check($"[{variant}] audio default flag of a non-Hoshi file left alone", string.Join(",", AudioDefaults(f)) == audioBefore);
}
{
    var d = Dir("flagkeep");
    string f = MakeRich(Path.Combine(d, "stereo.mkv"), 2, "default");
    string h = FileHash(f);
    var r = await RunT(toolsMkv, f, o => { o.ClearDefaultSubtitles = true; o.KeepOriginalFile = true; });
    Check("keep-original mode: an original Hoshi did not make is never edited", r.Status == FileStatus.AlreadyStereo && FileHash(f) == h, r.Status.ToString());

    string g = MakeRich(Path.Combine(d, "film.mkv"), 6, "default");
    await Run(g);
    var r2 = await RunT(toolsMkv, g, o => { o.DefaultAudio = DefaultAudioChoice.Original; o.KeepOriginalFile = true; });
    Check("keep-original mode: Hoshi's own file may still get its default track changed", r2.Status == FileStatus.FlagsFixed && string.Join(",", AudioDefaults(g)) == "0,0,1", r2.Status + " " + string.Join(",", AudioDefaults(g)));
}
if (!OperatingSystem.IsWindows() && mkvprop != null)
{
    var d = Dir("flagfallback");
    string f = MakeRich(Path.Combine(d, "film.mkv"), 6, "default");
    await Run(f);
    var before = Fingerprint(f, 3, 1);
    // "false" exits with 1 and changes nothing, like a mkvpropedit that cannot help: the ffmpeg copy must take over.
    var r = await RunT(new ToolPaths("ffmpeg", "ffprobe", "/bin/false"), f, o => { o.DefaultAudio = DefaultAudioChoice.Original; o.ClearDefaultSubtitles = true; });
    Check("broken mkvpropedit: falls back to the ffmpeg copy", r.Status == FileStatus.FlagsFixed && string.Join(",", AudioDefaults(f)) == "0,0,1" && string.Join("|", SubFlags(f)) == "0,0", r.Status + " " + r.Message);
    Check("  nothing lost on the fallback", Fingerprint(f, 3, 1).SequenceEqual(before) && Chapters(f) == 2 && Attachments(f) == 1 && !Leftovers(d).Any());
}
{
    var d = Dir("flaglow");
    string f = MakeRich(Path.Combine(d, "stereo.mkv"), 2, "default");
    string h = FileHash(f);
    var r = await RunT(tools, f, o => { o.ClearDefaultSubtitles = true; o.FreeSpaceHeadroomBytes = long.MaxValue / 4; });
    Check("ffmpeg copy path: low disk space leaves the file alone", r.Status == FileStatus.Error && FileHash(f) == h && !Leftovers(d).Any(), r.Status + " " + r.Message);
}

// ====================================================================
Section("Default track and subtitle flags: mp4 and the library run");
{
    var d = Dir("flagmp4");
    string f = Path.Combine(d, "film.mp4");
    string srt = Path.Combine(d, "s.srt"); File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nHi\n");
    var r0 = Exec("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=160x90:d=6:r=24", "-f", "lavfi", "-i", $"aevalsrc={AudioExpr(6, 6)}:s=48000:d=6:c=5.1", "-i", srt,
        "-map", "0:v", "-map", "1:a", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "mov_text", "-disposition:s:0", "default", f);
    Check("test source: mp4 whose subtitle is flagged default", r0.Code == 0 && string.Join("|", SubFlags(f)) == "1,0", r0.Err + string.Join("|", SubFlags(f)));
    var res = await Run(f, o => o.ClearDefaultSubtitles = true);
    string mkv = Path.Combine(d, "film.mkv");
    Check("mp4 -> mkv with subtitles off by default", res.Status == FileStatus.Converted && File.Exists(mkv) && !File.Exists(f), res.Status + " " + res.Message);
    Check("  the mkv's subtitle is not default", File.Exists(mkv) && string.Join("|", SubFlags(mkv)) == "0,0", File.Exists(mkv) ? string.Join("|", SubFlags(mkv)) : "no mkv");
    Check("  the 2.0 is the default audio", File.Exists(mkv) && string.Join(",", AudioDefaults(mkv)) == "1,0,0");

    string g = Path.Combine(d, "plain.mp4");
    Exec("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=160x90:d=6:r=24", "-f", "lavfi", "-i", "sine=d=6", "-i", srt, "-map", "0:v", "-map", "1:a", "-map", "2",
        "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "mov_text", "-disposition:s:0", "default", g);
    var r2 = await Run(g, o => o.ClearDefaultSubtitles = true);
    string gm = Path.Combine(d, "plain.mkv");
    Check("stereo mp4 remux-only: subtitles off by default too", r2.Status == FileStatus.Remuxed && File.Exists(gm) && string.Join("|", SubFlags(gm)) == "0,0", r2.Status + " " + r2.Message);
}
{
    var d = Dir("flagmp4keep");
    string f = MakeSource(Path.Combine(d, "film.mp4"), 6);
    await Run(f, o => o.RemuxToMkv = false);               // stays an mp4 with Hoshi's tracks
    string orig = Md5(f, "0:a:2"); string vid = Md5(f, "0:v:0");
    var i0 = await Audio(f);
    var r = await Run(f, o => { o.RemuxToMkv = false; o.DefaultAudio = DefaultAudioChoice.Original; });
    var i1 = await Audio(f);
    Check("mp4 kept as mp4: default audio switched without a redo", r.Status == FileStatus.FlagsFixed && string.Join(",", AudioDefaults(f)) == "0,0,1", r.Status + " " + r.Message + " " + string.Join(",", AudioDefaults(f)));
    Check("  audio and video untouched, Hoshi's marker kept, still an mp4", Md5(f, "0:a:2") == orig && Md5(f, "0:v:0") == vid && i1.Marker == i0.Marker && i1.Streams.Count == 3 && i1.Streams[0].Generated && i1.Streams[1].Generated && Path.GetExtension(f) == ".mp4" && !Leftovers(d).Any());
    var r2 = await Run(f, o => { o.RemuxToMkv = false; o.DefaultAudio = DefaultAudioChoice.Original; });
    Check("  and the next run leaves it alone", r2.Status == FileStatus.AlreadyStereo, r2.Status.ToString());
}
{
    var d = Dir("flaglib");
    string a = MakeRich(Path.Combine(d, "a.mkv"), 6, "default");
    string b = MakeRich(Path.Combine(d, "b.mkv"), 2, "default");
    var o1 = new HoshiOptions();
    var lib1 = await new LibraryRunner(toolsMkv, o1, null, new RunMonitor()).RunAsync(new[] { d }, "test", default);   // first, an ordinary run
    var o2 = new HoshiOptions { ClearDefaultSubtitles = true, DefaultAudio = DefaultAudioChoice.Original, DryRun = true };
    var simSum = await new LibraryRunner(toolsMkv, o2, null, new RunMonitor()).RunAsync(new[] { d }, "test", default);
    Check("library simulate: both files listed as 'would correct'", simSum.Rows.Any(r => r.Label.StartsWith("Would correct default") && r.Count == 2) && simSum.ChangedCount == 0, string.Join(" | ", simSum.Rows.Select(r => r.Count + " " + r.Label)));
    var o3 = new HoshiOptions { ClearDefaultSubtitles = true, DefaultAudio = DefaultAudioChoice.Original };
    var runSum = await new LibraryRunner(toolsMkv, o3, null, new RunMonitor()).RunAsync(new[] { d }, "test", default);
    Check("library run: 2 files corrected and counted as changed (so Jellyfin rescans)", runSum.ChangedCount == 2 && runSum.Rows.Any(r => r.Label.StartsWith("Default audio / subtitles corrected") && r.Count == 2), string.Join(" | ", runSum.Rows.Select(r => r.Count + " " + r.Label)));
    Check("  the log sentence says so", runSum.Lines.Any(l => l.Contains("orrected default tracks on 2")), string.Join(" / ", runSum.Lines));
    Check("  result: a has original as default audio, both have no default subtitle", string.Join(",", AudioDefaults(a)) == "0,0,1" && string.Join("|", SubFlags(a)) == "0,0" && string.Join("|", SubFlags(b)) == "0,0");
}

// ====================================================================
Section("Options and helpers");
{
    Check("extension parsing", HoshiOptions.ParseExtensions("MP4, .mkv ;avi").SetEquals(new[] { ".mp4", ".mkv", ".avi" }));
    Check("empty extension list falls back to defaults", HoshiOptions.ParseExtensions("").Count == HoshiOptions.DefaultExtensions.Length);
    Check("stardate: 2 Dec 2026 11:18 -> 261202.4", Stardate.At(new DateTime(2026, 12, 2, 11, 18, 0)) == "261202.4", Stardate.At(new DateTime(2026, 12, 2, 11, 18, 0)));
    Check("stardate midnight .0 / noon .5 / 23:59 .9", Stardate.At(new DateTime(2026, 1, 1, 0, 0, 0)).EndsWith(".0") && Stardate.At(new DateTime(2026, 1, 1, 12, 0, 0)).EndsWith(".5") && Stardate.At(new DateTime(2026, 1, 1, 23, 59, 0)).EndsWith(".9"));
    Check("unknown profile falls back to cinema", Profiles.Get("nonsense").Name == "cinema");
    Check("five profiles", Profiles.All.Count == 5);
    var tc = new LibraryRunner(new ToolPaths("definitely-not-ffmpeg", "ffprobe"), new HoshiOptions(), null, new RunMonitor());
    bool threw = false; try { await tc.RunAsync(new[] { root }, "t", default); } catch (InvalidOperationException) { threw = true; }
    Check("missing ffmpeg gives a clear error", threw);
}

try { Directory.Delete(root, true); } catch { }
Console.WriteLine($"\n{pass} passed, {fail} failed");
if (fail > 0) { Console.WriteLine("Failed: " + string.Join("; ", failures)); return 1; }
return 0;
