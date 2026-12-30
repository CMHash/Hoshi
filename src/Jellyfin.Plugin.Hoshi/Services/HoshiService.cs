using System.Text.Json;
using Hoshi.Core;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Hoshi.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Hoshi.Services;

public sealed record LibraryDto(string Id, string Name, string Type, string[] Locations);
public sealed record SearchHit(string Name, int? Year, string Path);
public sealed record ItemList(IReadOnlyList<SearchHit> Items, int Total);
public sealed record SampleInfo(string Name, long Bytes, DateTime ModifiedUtc);

/// <summary>
/// One shared service: owns the single active run, the live monitor, the last log, library lookups and
/// samples. The dashboard API and both scheduled tasks all go through it, so only one run exists at a time.
/// </summary>
public sealed class HoshiService
{
    private readonly ILibraryManager _library;
    private readonly IMediaEncoder _encoder;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<HoshiService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lastLock = new();
    private CancellationTokenSource? _cts;
    private RunSummary? _last;

    public HoshiService(ILibraryManager library, IMediaEncoder encoder, IApplicationPaths paths, ILogger<HoshiService> log)
    {
        _library = library; _encoder = encoder; _paths = paths; _log = log;
        _last = LoadLast();
    }

    public RunMonitor Monitor { get; } = new();

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;
    private string DataDir => Path.Combine(_paths.DataPath, "hoshi");
    private string LastPath => Path.Combine(DataDir, "last-run.json");

    public bool IsRunning => _gate.CurrentCount == 0;

    public RunSummary? LastSummary { get { lock (_lastLock) return _last; } }

    // ------------------------------------------------------------------ settings -> options

    public ToolPaths ResolveTools(PluginConfiguration c) => new(
        string.IsNullOrWhiteSpace(c.FfmpegPath) ? _encoder.EncoderPath : c.FfmpegPath.Trim(),
        string.IsNullOrWhiteSpace(c.FfprobePath) ? _encoder.ProbePath : c.FfprobePath.Trim(),
        c.UseMkvPropEdit ? FlagTools.FindMkvPropEdit(c.MkvPropEditPath) : null);

    private static HoshiOptions BuildOptions(PluginConfiguration c, bool dryRun, bool redo) => new()
    {
        Profile = Profiles.Exists(c.Profile) ? c.Profile : Profiles.DefaultName,
        DuckDepthDb = Math.Clamp(c.DuckDepthDb, 3, 30),
        Keep21Track = c.Keep21Track,
        DefaultAudio = HoshiOptions.ParseDefaultAudio(c.DefaultAudio),
        ClearDefaultSubtitles = c.DisableDefaultSubtitles,
        ClearForcedSubtitles = c.DisableDefaultSubtitles && c.AlsoDisableForcedSubtitles,
        KeepOriginalFile = c.KeepOriginalFile,
        RemuxToMkv = c.RemuxToMkv,
        DryRun = dryRun,
        Redo = redo,
        Workers = Math.Clamp(c.Workers, 1, 8),
        Language = c.Language ?? "",
        Extensions = HoshiOptions.ParseExtensions(c.Extensions),
        FreeSpaceHeadroomBytes = (long)(Math.Max(0, c.FreeSpaceHeadroomGb) * 1024 * 1024 * 1024),
    };

    private string StatePath(PluginConfiguration c) =>
        string.IsNullOrWhiteSpace(c.StateFilePath) ? Path.Combine(DataDir, "state.json") : c.StateFilePath.Trim();

    public string CurrentSampleDir => SampleDir(Config);

    public string SampleDir(PluginConfiguration c) =>
        string.IsNullOrWhiteSpace(c.SampleFolder) ? Path.Combine(DataDir, "samples") : c.SampleFolder.Trim();

    // ------------------------------------------------------------------ libraries

    private static bool IsVideoLibrary(VirtualFolderInfo f) =>
        f.CollectionType is null or CollectionTypeOptions.movies or CollectionTypeOptions.tvshows
            or CollectionTypeOptions.musicvideos or CollectionTypeOptions.homevideos
            or CollectionTypeOptions.boxsets or CollectionTypeOptions.mixed;

    public IReadOnlyList<LibraryDto> GetLibraries() =>
        _library.GetVirtualFolders().Where(IsVideoLibrary)
            .Select(f => new LibraryDto(f.ItemId ?? "", f.Name ?? "", f.CollectionType?.ToString() ?? "mixed", f.Locations ?? Array.Empty<string>()))
            .ToList();

    private IReadOnlyList<string> ResolveRoots(PluginConfiguration c)
    {
        var libs = GetLibraries();
        if (!c.AllLibraries)
        {
            var wanted = new HashSet<string>(c.SelectedLibraryIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            libs = libs.Where(l => wanted.Contains(l.Id)).ToList();
        }
        return libs.SelectMany(l => l.Locations).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
    }

    private bool IsInsideLibraries(string path)
    {
        var full = Path.GetFullPath(path);
        return _library.GetVirtualFolders().SelectMany(f => f.Locations ?? Array.Empty<string>())
            .Any(loc => full.StartsWith(Path.GetFullPath(loc).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    public IReadOnlyList<SearchHit> Search(string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return Array.Empty<SearchHit>();
        var items = _library.GetItemList(new InternalItemsQuery
        {
            SearchTerm = term.Trim(),
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.MusicVideo, BaseItemKind.Video },
            Recursive = true,
            Limit = 20,
        });
        return items.Where(i => !string.IsNullOrEmpty(i.Path))
            .Select(i => new SearchHit(i.Name ?? Path.GetFileNameWithoutExtension(i.Path), i.ProductionYear, i.Path))
            .ToList();
    }

    /// <summary>Movies and episodes of one library (by name), filtered by title or folder text, for picking single files.</summary>
    public ItemList ListItems(string library, string? term)
    {
        const int max = 200;
        var lib = GetLibraries().FirstOrDefault(l => string.Equals(l.Name, library, StringComparison.Ordinal));
        if (lib is null) return new ItemList(Array.Empty<SearchHit>(), 0);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var roots = lib.Locations.Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => Path.GetFullPath(l).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToArray();
        var extensions = HoshiOptions.ParseExtensions(Config.Extensions);
        var t = term?.Trim() ?? "";
        var hits = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.MusicVideo, BaseItemKind.Video },
                Recursive = true,
            })
            .Where(i => !string.IsNullOrEmpty(i.Path) && extensions.Contains(Path.GetExtension(i.Path)))
            .Select(i => (Item: i, Root: roots.FirstOrDefault(r => i.Path.StartsWith(r, cmp))))
            .Where(x => x.Root != null)
            // Name shown is the path inside the library, so episodes carry their show and season.
            .Select(x => new SearchHit(x.Item.Path.Substring(x.Root!.Length), x.Item.ProductionYear, x.Item.Path))
            .Where(h => h.Name.Contains(t, StringComparison.OrdinalIgnoreCase))
            .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ItemList(hits.Take(max).ToList(), hits.Count);
    }

    // ------------------------------------------------------------------ runs

    /// <summary>Start a run in the background (the dashboard buttons). Returns false if one is already running.</summary>
    public (bool Started, string? Error) StartBackground(bool dryRun, bool redo, IReadOnlyList<string>? files = null, bool force = false)
    {
        if (!_gate.Wait(0)) return (false, "A run is already in progress.");
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(async () =>
        {
            try { await ExecuteLockedAsync(dryRun, redo, files is null ? "dashboard" : "dashboard (picked files)", null, cts.Token, files, force).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogError(ex, "Hoshi run failed"); }
            finally { _cts = null; cts.Dispose(); _gate.Release(); }
        });
        return (true, null);
    }

    /// <summary>The scheduled tasks. Throws when ffmpeg is missing, so Jellyfin shows the task as failed.</summary>
    public async Task RunScheduledAsync(bool redo, IProgress<double> progress, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            _log.LogWarning("Hoshi: a run is already in progress; this scheduled run was skipped.");
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = linked;
        try
        {
            await ExecuteLockedAsync(Config.SimulationMode, redo, redo ? "scheduled (redo)" : "scheduled", progress, linked.Token).ConfigureAwait(false);
        }
        finally { _cts = null; _gate.Release(); }
    }

    /// <summary>Null if every picked file may be processed, otherwise the reason.</summary>
    public string? CheckPicked(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return "No files were picked.";
        var bad = files.FirstOrDefault(f => string.IsNullOrWhiteSpace(f) || !File.Exists(f) || !IsInsideLibraries(f));
        return bad is null ? null : $"Not a file in your libraries: {bad}";
    }

    public void Cancel() { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } }

    private async Task ExecuteLockedAsync(bool dryRun, bool redo, string trigger, IProgress<double>? progress, CancellationToken ct, IReadOnlyList<string>? files = null, bool force = false)
    {
        var cfg = Config;
        var options = BuildOptions(cfg, dryRun, redo);
        // Forced redo of the libraries is remembered until it finishes; picked files are a one-off.
        var forceFile = Path.Combine(DataDir, "force-redo.txt");
        bool rememberForce = redo && force && !dryRun && files is null;
        if (redo && force) options.RebuildBefore = files is null ? ForceRedo.Begin(forceFile, rememberForce) : DateTime.UtcNow;
        var tools = ResolveTools(cfg);
        var roots = files ?? ResolveRoots(cfg);   // picked files replace the library folders for this run only
        _log.LogInformation("Hoshi: hailing frequencies open ({Trigger}, profile {Profile}, {Mode}, {Count} path(s)).",
            trigger, options.Profile, dryRun ? "simulation" : redo ? "redo" : "live", roots.Count);

        var runner = new LibraryRunner(tools, options, new ProcessedState(StatePath(cfg)), Monitor);
        RunSummary summary;
        try
        {
            summary = await runner.RunAsync(roots, trigger, ct, progress).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            Monitor.Log("RED ALERT", "alert", ex.Message);
            _log.LogError("Hoshi: {Message}", ex.Message);
            throw;
        }

        if (rememberForce && !summary.Cancelled && summary.Errors == 0) ForceRedo.Complete(forceFile);

        if (summary.ChangedCount > 0 && !dryRun && cfg.RefreshLibraryAfterRun)
        {
            _library.QueueLibraryScan();
            summary.HostNote = "Jellyfin has been asked to rescan the library so the changes show up.";
            summary.Lines.Add(summary.HostNote);
        }

        foreach (var line in summary.Lines) _log.LogInformation("Hoshi's log, stardate {Stardate}: {Line}", summary.Stardate, line);
        foreach (var n in summary.NotRemuxed) _log.LogWarning("Hoshi: unable to comply. {Path}: {Reason}", n.Path, n.Reason);
        SaveLast(summary);
    }

    // ------------------------------------------------------------------ last log

    private RunSummary? LoadLast()
    {
        try { return JsonSerializer.Deserialize<RunSummary>(File.ReadAllText(LastPath)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private void SaveLast(RunSummary s)
    {
        lock (_lastLock) _last = s;
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(LastPath, JsonSerializer.Serialize(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Hoshi: could not save the last log: {Message}", ex.Message);
        }
    }

    // ------------------------------------------------------------------ samples

    public async Task<(string? Name, string? Error)> BuildSampleAsync(string path, string start, int length, CancellationToken ct)
    {
        var cfg = Config;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return (null, "That file does not exist.");
        if (!IsInsideLibraries(path)) return (null, "That file is not inside one of your libraries.");
        var r = await SampleBuilder.BuildAsync(ResolveTools(cfg), path, SampleDir(cfg), start, length,
            Math.Clamp(cfg.DuckDepthDb, 3, 30), cfg.Language, ct).ConfigureAwait(false);
        return r.Path is null ? (null, r.Error) : (Path.GetFileName(r.Path), null);
    }

    public IReadOnlyList<SampleInfo> ListSamples()
    {
        var dir = SampleDir(Config);
        if (!Directory.Exists(dir)) return Array.Empty<SampleInfo>();
        return new DirectoryInfo(dir).GetFiles("*_SAMPLE.mkv").OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new SampleInfo(f.Name, f.Length, f.LastWriteTimeUtc)).ToList();
    }

    /// <summary>Full path of a sample, or null. Only plain file names ending in _SAMPLE.mkv are accepted.</summary>
    public string? ResolveSample(string name)
    {
        if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || !name.EndsWith("_SAMPLE.mkv", StringComparison.Ordinal)) return null;
        var full = Path.Combine(SampleDir(Config), name);
        return File.Exists(full) ? full : null;
    }

    /// <summary>Path of the mkvpropedit that will be used for in-place flag edits, or null (flags are then edited with an ffmpeg copy).</summary>
    public string? FlagToolPath => ResolveTools(Config).MkvPropEdit;

    public async Task<(string Ffmpeg, string? Version)> DescribeToolsAsync(CancellationToken ct)
    {
        var tools = ResolveTools(Config);
        return (tools.Ffmpeg, await LibraryRunner.FfmpegVersionAsync(tools, ct).ConfigureAwait(false));
    }
}
