// Shell integration test: runs the REAL HoshiService, scheduled tasks and API controller (compiled from the plugin
// sources) against fake Jellyfin services and synthetic films. Run: dotnet run --project tests/JellyfinStubs
using System.Diagnostics;
using Hoshi.Core;
using Jellyfin.Plugin.Hoshi;
using Jellyfin.Plugin.Hoshi.Api;
using Jellyfin.Plugin.Hoshi.Configuration;
using Jellyfin.Plugin.Hoshi.ScheduledTasks;
using Jellyfin.Plugin.Hoshi.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

int pass = 0, fail = 0;
void Check(string n, bool ok, string d = "") { if (ok) { pass++; Console.WriteLine("  ok    " + n); } else { fail++; Console.WriteLine("  FAIL  " + n + "  " + d); } }

string root = Path.Combine(Path.GetTempPath(), "hoshi_shell_" + Environment.ProcessId);
string data = Path.Combine(root, "data"), movies = Path.Combine(root, "movies"), shows = Path.Combine(root, "shows"), music = Path.Combine(root, "music");
foreach (var d in new[] { data, movies, shows, music }) Directory.CreateDirectory(d);

void Make(string path, int ch, double secs = 8)
{
    var ex = string.Join("|", Enumerable.Range(0, ch).Select(i => ch >= 5 && i == 2 ? @"(between(t\,2\,4))*(random(1)-0.5)*0.4" : $"0.1*sin(2*PI*{200 + 40 * i}*t)"));
    string layout = ch == 6 ? "5.1" : "stereo";
    string codec = path.EndsWith(".mkv") ? "flac" : "aac";
    var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in new[] { "-y", "-v", "error", "-f", "lavfi", "-i", $"testsrc=s=320x180:d={secs}:r=24", "-f", "lavfi", "-i", $"aevalsrc={ex}:s=48000:d={secs}:c={layout}",
        "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", codec, path }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit();
}
int AudioTracks(string f)
{
    var psi = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in new[] { "-v", "error", "-select_streams", "a", "-show_entries", "stream=index", "-of", "csv=p=0", f }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!; var o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
    return o.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
}
string Hash(string f) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));

string a = Path.Combine(movies, "Alpha (2020).mkv"), b = Path.Combine(movies, "Beta (2021).mp4"), c = Path.Combine(movies, "Gamma (2019).mkv");
string ep = Path.Combine(shows, "Show S01E01.mkv"), song = Path.Combine(music, "Concert.mkv");
Make(a, 6); Make(b, 6); Make(c, 2); Make(ep, 6); Make(song, 6);
string hEp = Hash(ep), hSong = Hash(song), hA0 = Hash(a), hC = Hash(c);

var fake = new FakeLibrary
{
    Folders =
    {
        new VirtualFolderInfo { Name = "Movies", ItemId = "aaa111", CollectionType = CollectionTypeOptions.movies, Locations = new[] { movies } },
        new VirtualFolderInfo { Name = "Shows", ItemId = "bbb222", CollectionType = CollectionTypeOptions.tvshows, Locations = new[] { shows } },
        new VirtualFolderInfo { Name = "Music", ItemId = "ccc333", CollectionType = CollectionTypeOptions.music, Locations = new[] { music } },
    },
    Items = { new BaseItem { Name = "Alpha", Path = a, ProductionYear = 2020 } },
};
var paths = new FakePaths { DataPath = data };
var plugin = new Plugin(paths, new FakeXml());
var cfg = new PluginConfiguration();
typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetProperty("Configuration")!.GetSetMethod(true)!.Invoke(plugin, new object[] { cfg });
var svc = new HoshiService(fake, new FakeEncoder(), paths, NullLogger<HoshiService>.Instance);
var ctl = new HoshiController(svc);
var scan = new HoshiScanTask(svc); var redoTask = new HoshiRedoTask(svc);

Console.WriteLine("\n== Plugin metadata, libraries, tasks");
Check("plugin id is the stable GUID", plugin.Id == Guid.Parse("0ccaa91d-6593-4cd9-90fd-8e8f8ad29aeb"));
var page = plugin.GetPages().Single();
Check("config page resource exists in the assembly", typeof(Plugin).Assembly.GetManifestResourceNames().Contains(page.EmbeddedResourcePath), page.EmbeddedResourcePath);
var html = new StreamReader(typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)!).ReadToEnd();
Check("page carries the plugin id and the LCARS title", html.Contains("0ccaa91d-6593-4cd9-90fd-8e8f8ad29aeb") && html.Contains("Communications Officer"));
Check("page never writes server text with innerHTML", !html.Contains("innerHTML"));
Check("music library is excluded, two video libraries listed", svc.GetLibraries().Select(l => l.Name).OrderBy(x => x).SequenceEqual(new[] { "Movies", "Shows" }));
Check("scan task: daily trigger at 03:00", scan.GetDefaultTriggers().Single() is { Type: MediaBrowser.Model.Tasks.TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks: var t } && t == TimeSpan.FromHours(3).Ticks);
Check("redo task: no default trigger, distinct key", !redoTask.GetDefaultTriggers().Any() && redoTask.Key != scan.Key);

Console.WriteLine("\n== Scheduled run defaults to simulation");
var pr = new List<double>();
await scan.ExecuteAsync(new Progress<double>(x => { lock (pr) pr.Add(x); }), default);
Check("nothing changed in simulation", Hash(a) == hA0 && Hash(c) == hC && File.Exists(b) && Hash(ep) == hEp);
Check("last log says simulation, would-process rows", svc.LastSummary is { DryRun: true } s0 && s0.Rows.Any(r => r.Label.Contains("Would")), svc.LastSummary?.Lines.FirstOrDefault());
Check("no library rescan after a simulation", fake.Scans == 0);
var st = (ctl.GetStatus() as OkObjectResult)?.Value;
Check("controller Status returns live + last", st != null && st.GetType().GetProperty("Live") != null && st.GetType().GetProperty("Last")!.GetValue(st) != null);

Console.WriteLine("\n== Live scheduled run, only the chosen library");
cfg.SimulationMode = false; cfg.AllLibraries = false; cfg.SelectedLibraryIds = new[] { "AAA111" };   // id match is case-insensitive
var live = new List<double>();
await scan.ExecuteAsync(new Progress<double>(x => { lock (live) live.Add(x); }), default);
await Task.Delay(200);
Check("Alpha converted in place (3 tracks)", AudioTracks(a) == 3);
Check("Beta mp4 became mkv", File.Exists(Path.Combine(movies, "Beta (2021).mkv")) && !File.Exists(b));
Check("stereo Gamma untouched", Hash(c) == hC);
Check("unselected Shows library untouched", Hash(ep) == hEp);
Check("music library never touched", Hash(song) == hSong);
Check("Jellyfin was asked to rescan once", fake.Scans == 1, fake.Scans.ToString());
Check("summary mentions the rescan", svc.LastSummary!.Lines.Any(l => l.Contains("rescan")));
Check("last-run.json written and reloaded by a new service", new HoshiService(fake, new FakeEncoder(), paths, NullLogger<HoshiService>.Instance).LastSummary?.Stardate == svc.LastSummary.Stardate);
Check("scheduled task reports progress up to 100%", live.Count > 0 && live.Max() >= 99.9 && live.Zip(live.Skip(1), (x, y) => y >= x - 0.01).All(v => v), live.Count + " reports, max " + (live.Count > 0 ? live.Max() : 0));

Console.WriteLine("\n== Redo task");
cfg.Profile = "clear"; cfg.AllLibraries = true;
string alphaBefore = Hash(a);
await redoTask.ExecuteAsync(new Progress<double>(), default);
var pi = new MediaProbe(new ToolPaths("ffmpeg", "ffprobe"));
var ai = await pi.GetAudioInfoAsync(a, default);
Check("redo rebuilt Alpha with the new profile", ai!.Marker == "clear" && ai.Streams.Count == 3 && Hash(a) != alphaBefore);
Check("redo also picked up the Shows library (all libraries now)", AudioTracks(ep) == 3);
Check("music still untouched", Hash(song) == hSong);

Console.WriteLine("\n== Background run: single run at a time, cancel");
string big = Path.Combine(movies, "Big (2018).mkv"); Make(big, 6, 400); string hBig = Hash(big);
cfg.Profile = "cinema"; cfg.AllLibraries = false; cfg.SelectedLibraryIds = new[] { "aaa111" };
var r1 = ctl.Run(new RunRequest { DryRun = false });
Check("Run returns OK", r1 is OkObjectResult);
await Task.Delay(800);
var r2 = ctl.Run(new RunRequest { DryRun = true });
Check("second Run is refused with 409", r2 is ConflictObjectResult);
Check("service reports running + live progress", svc.IsRunning && svc.Monitor.Snapshot().Running);
var skipped = new List<string>();
await scan.ExecuteAsync(new Progress<double>(), default);      // scheduled task while a run is active: skipped, not stacked
Check("a scheduled run during a run is skipped quietly", svc.IsRunning);
ctl.Cancel();
for (int i = 0; i < 100 && svc.IsRunning; i++) await Task.Delay(100);
Check("cancel stops the run", !svc.IsRunning && svc.LastSummary!.Cancelled);
Check("cancelled run left the big file intact, no temp", Hash(big) == hBig && !Directory.GetFiles(movies, "*_tmp_stereo*").Any());

Console.WriteLine("\n== Samples and search");
var hits = svc.Search("alpha");
Check("search returns the library item", hits.Count == 1 && hits[0].Year == 2020);
Check("empty search returns nothing", svc.Search("  ").Count == 0);
var outside = await svc.BuildSampleAsync(Path.Combine(root, "outside.mkv"), "00:00:01", 10, default);
Check("sample refuses a missing file", outside.Name == null);
string stray = Path.Combine(root, "stray.mkv"); Make(stray, 6);
var stray1 = await svc.BuildSampleAsync(stray, "00:00:01", 10, default);
Check("sample refuses a file outside the libraries", stray1.Name == null && stray1.Error!.Contains("not inside"), stray1.Error);
string src2 = Path.Combine(movies, "Delta (2022).mkv"); Make(src2, 6, 30);
var ok = await svc.BuildSampleAsync(src2, "00:00:05", 10, default);
Check("sample built from a library file", ok.Name == "Delta (2022)_SAMPLE.mkv" && AudioTracks(Path.Combine(svc.CurrentSampleDir, ok.Name!)) == 6, ok.Error);
Check("sample list contains it", svc.ListSamples().Any(x => x.Name == ok.Name));
Check("download resolves a real sample", svc.ResolveSample(ok.Name!) != null);
Check("download refuses path traversal and other files", svc.ResolveSample("../state.json") == null && svc.ResolveSample("..\\x_SAMPLE.mkv") == null && svc.ResolveSample("state.json") == null);
Check("a sample is never picked up by a library scan", !Scanner.Find(new[] { svc.CurrentSampleDir }, new HashSet<string> { ".mkv" }).Any());

Console.WriteLine("\n== Default track and subtitles (settings -> engine, no redo)");
{
    string subFilm = Path.Combine(movies, "Delta Subs (2018).mkv");
    string srt = Path.Combine(root, "d.srt"); File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nHi\n");
    var mk = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
    foreach (var x in new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=320x180:d=6:r=24", "-f", "lavfi", "-i", "sine=d=6", "-i", srt, "-map", "0:v", "-map", "1:a", "-map", "2",
        "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "flac", "-c:s", "srt", "-disposition:s:0", "default", subFilm }) mk.ArgumentList.Add(x);
    using (var pm = Process.Start(mk)!) { pm.StandardError.ReadToEnd(); pm.WaitForExit(); }
    string Flags(string f, string kind, string what)
    {
        var psi = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var x in new[] { "-v", "error", "-select_streams", kind, "-show_entries", "stream_disposition=" + what, "-of", "csv=p=0", f }) psi.ArgumentList.Add(x);
        using var pq = Process.Start(psi)!; var o = pq.StandardOutput.ReadToEnd(); pq.WaitForExit();
        return string.Join("|", o.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
    Check("test file: subtitle starts flagged default, Alpha's 2.0 is the default audio", Flags(subFilm, "s", "default") == "1" && Flags(a, "a", "default") == "1|0|0", Flags(subFilm, "s", "default") + " / " + Flags(a, "a", "default"));

    cfg.AllLibraries = true; cfg.SimulationMode = true; cfg.DefaultAudio = "original"; cfg.DisableDefaultSubtitles = true; cfg.UseMkvPropEdit = true;
    string hA = Hash(a), hG = Hash(c), hS = Hash(subFilm);
    await scan.ExecuteAsync(new Progress<double>(), default);
    Check("scheduled simulation: reports the corrections, changes nothing", Hash(a) == hA && Hash(subFilm) == hS && svc.LastSummary is { DryRun: true } sm && sm.Rows.Any(r => r.Label.StartsWith("Would correct default")), svc.LastSummary?.Lines.FirstOrDefault());

    int scansBefore = fake.Scans;
    cfg.SimulationMode = false;
    await scan.ExecuteAsync(new Progress<double>(), default);
    Check("Alpha (processed earlier): original is now the default audio, no redo", Flags(a, "a", "default") == "0|0|1" && AudioTracks(a) == 3, Flags(a, "a", "default"));
    Check("subtitle film: subtitles no longer switch on by default", Flags(subFilm, "s", "default") == "0", Flags(subFilm, "s", "default"));
    Check("stereo film without subtitles untouched", Hash(c) == hG);
    Check("Jellyfin was asked to rescan because flags changed", fake.Scans == scansBefore + 1, $"{scansBefore} -> {fake.Scans}");
    Check("last log counts the corrections", svc.LastSummary!.Rows.Any(r => r.Label.StartsWith("Default audio / subtitles corrected") && r.Count >= 2), string.Join(" | ", svc.LastSummary.Rows.Select(r => r.Count + " " + r.Label)));
    string hA2 = Hash(a);
    await scan.ExecuteAsync(new Progress<double>(), default);
    Check("running again changes nothing", Hash(a) == hA2 && svc.LastSummary!.ChangedCount == 0);

    ctl.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };   // the server supplies this
    var env = (await ctl.GetEnvironment() as OkObjectResult)!.Value!;
    var tool = env.GetType().GetProperty("MkvPropEdit")!.GetValue(env) as string;
    Check("environment endpoint reports mkvpropedit (found in this container)", tool != null && File.Exists(tool), tool ?? "null");
    cfg.UseMkvPropEdit = false;
    var env2 = (await ctl.GetEnvironment() as OkObjectResult)!.Value!;
    Check("switched off in settings: reported as not used", env2.GetType().GetProperty("MkvPropEdit")!.GetValue(env2) == null);
    cfg.UseMkvPropEdit = true; cfg.DefaultAudio = "stereo"; cfg.DisableDefaultSubtitles = false;
    await scan.ExecuteAsync(new Progress<double>(), default);
    Check("settings back to 2.0: the flag moves back on its own", Flags(a, "a", "default") == "1|0|0", Flags(a, "a", "default"));
    Check("(subtitles option off again never turns a flag back on by itself)", Flags(subFilm, "s", "default") == "0");
}

Console.WriteLine("\n== Errors");
cfg.FfmpegPath = "definitely-not-ffmpeg";
bool threw = false; try { await scan.ExecuteAsync(new Progress<double>(), default); } catch (InvalidOperationException) { threw = true; }
Check("missing ffmpeg fails the scheduled task visibly", threw);
Check("and releases the run lock", !svc.IsRunning);
cfg.FfmpegPath = "";
Check("profiles endpoint lists five, one default", (ctl.GetProfiles() as OkObjectResult)!.Value is System.Collections.IEnumerable e && e.Cast<object>().Count() == 5);

Console.WriteLine("\n== Picked files");
string p1 = Path.Combine(movies, "Pick one.mkv"), p2 = Path.Combine(movies, "Pick two.mkv"), strayFile = Path.Combine(root, "outside.mkv");
Make(p1, 6); Make(p2, 6); Make(strayFile, 6);
string h2 = Hash(p2);
fake.Items.Add(new BaseItem { Name = "Pick one", Path = p1 });
var listed = svc.ListItems("Movies", "pick");
Check("item list filters by library and text", listed.Total == 1 && listed.Items[0].Path == p1);
Check("unknown library lists nothing", svc.ListItems("Nope", "").Total == 0);
Check("file outside libraries refused", ctl.Run(new RunRequest { Files = new[] { p1, strayFile } }) is BadRequestObjectResult);
Check("empty pick refused, no whole-library fallback", ctl.Run(new RunRequest { Files = Array.Empty<string>() }) is BadRequestObjectResult);
Check("picked run starts", ctl.Run(new RunRequest { Files = new[] { p1 } }) is OkObjectResult);
while (svc.IsRunning) await Task.Delay(100);
Check("only the picked file changed", AudioTracks(p1) == 3 && Hash(p2) == h2);

try { Directory.Delete(root, true); } catch { }
Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// ---------------------------------------------------------------- fakes
class FakeXml : IXmlSerializer { }
class FakeEncoder : IMediaEncoder { public string EncoderPath => "ffmpeg"; public string ProbePath => "ffprobe"; }
class FakePaths : IApplicationPaths
{
    public string ProgramDataPath { get; set; } = ""; public string DataPath { get; set; } = "";
    public string PluginConfigurationsPath { get; set; } = ""; public string CachePath { get; set; } = ""; public string TempDirectory { get; set; } = "";
}
class FakeLibrary : ILibraryManager
{
    public List<VirtualFolderInfo> Folders { get; } = new();
    public List<BaseItem> Items { get; } = new();
    public int Scans;
    public List<VirtualFolderInfo> GetVirtualFolders() => Folders;
    public void QueueLibraryScan() => Scans++;
    public IReadOnlyList<BaseItem> GetItemList(InternalItemsQuery q) =>
        Items.Where(i => i.Name.Contains(q.SearchTerm ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
}
