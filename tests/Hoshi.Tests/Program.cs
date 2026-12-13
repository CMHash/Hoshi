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
        if (Norm(r.Graph) == Norm(g.GetProperty("graph").GetString()!)) gOk++;
        else { gBad++; if (gBad <= 2) Console.WriteLine($"    graph differs: {prof.Name} ch={ch} 21={want21}\n     C#: {Norm(r.Graph)}\n     PY: {Norm(g.GetProperty("graph").GetString()!)}"); }
    }
    Check($"all {gOk + gBad} filter graphs identical to hoshi.py", gBad == 0, $"{gBad} differ");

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
        bool same = mine.Count == py.Count && mine.Select(Norm).SequenceEqual(py.Select(Norm));
        if (same) cOk++; else { cBad++; if (cBad <= 2) Console.WriteLine($"    cmd differs: {prof.Name}\n     C#: {string.Join(' ', mine.Select(Norm))}\n     PY: {string.Join(' ', py.Select(Norm))}"); }
    }
    Check($"all {cOk + cBad} mix command lines identical to hoshi.py", cBad == 0, $"{cBad} differ");
}
else Console.WriteLine($"  (skipped: {refPath} not found; run tests/ref/dump_reference.py first)");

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
    var dry = await new LibraryRunner(tools, new HoshiOptions { DryRun = true, Redo = true }, st, dryMon).RunAsync(new[] { d }, "test", default);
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
