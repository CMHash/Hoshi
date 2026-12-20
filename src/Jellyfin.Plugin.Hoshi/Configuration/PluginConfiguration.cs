using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Hoshi.Configuration;

/// <summary>Settings saved by the dashboard page. Defaults match hoshi.py.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>cinema | clear | duck | nightmode | balanced</summary>
    public string Profile { get; set; } = "cinema";

    /// <summary>Duck profile and cinema: how far (dB) music/effects may dip under speech.</summary>
    public double DuckDepthDb { get; set; } = 9.0;

    /// <summary>Also build the 2.1 (AC-3) track for systems with a subwoofer.</summary>
    public bool Keep21Track { get; set; } = true;

    /// <summary>Which audio track plays by default in files that hold Hoshi's tracks: stereo (the 2.0), stereo21 (the 2.1) or original.
    /// Applied to new files and, without any redo, to files that were processed earlier.</summary>
    public string DefaultAudio { get; set; } = "stereo";

    /// <summary>Clear the "default" flag on subtitle tracks so subtitles do not switch on by themselves. The tracks stay in the file.</summary>
    public bool DisableDefaultSubtitles { get; set; }

    /// <summary>Only with DisableDefaultSubtitles: also switch off forced subtitle tracks (default and forced flags).</summary>
    public bool AlsoDisableForcedSubtitles { get; set; }

    /// <summary>Keep the original file and write a separate "_stereo" copy instead of replacing it.</summary>
    public bool KeepOriginalFile { get; set; }

    /// <summary>.mp4/.m4v/.mov files are remuxed to .mkv (mp4 cannot store track titles).</summary>
    public bool RemuxToMkv { get; set; } = true;

    /// <summary>Files processed at once. Keep 1 on a spinning disk.</summary>
    public int Workers { get; set; } = 1;

    /// <summary>Language tag for the new tracks when the source track has none.</summary>
    public string Language { get; set; } = "eng";

    /// <summary>Comma-separated extensions to look for.</summary>
    public string Extensions { get; set; } = "mp4,mkv,mov,avi,webm,m4v,wmv,flv";

    /// <summary>True: every video library. False: only SelectedLibraryIds.</summary>
    public bool AllLibraries { get; set; } = true;

    public string[] SelectedLibraryIds { get; set; } = Array.Empty<string>();

    /// <summary>Scheduled runs only SIMULATE until this is switched off (a safe first run).</summary>
    public bool SimulationMode { get; set; } = true;

    /// <summary>Ask Jellyfin to rescan after a run that changed files.</summary>
    public bool RefreshLibraryAfterRun { get; set; } = true;

    /// <summary>Free space (GB) that must remain beyond the temporary copy.</summary>
    public double FreeSpaceHeadroomGb { get; set; } = 1.0;

    /// <summary>Empty = use Jellyfin's own ffmpeg / ffprobe.</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    public string FfprobePath { get; set; } = string.Empty;

    /// <summary>Edit default / forced flags of .mkv files in place with mkvpropedit when it is installed (fast, no copy).
    /// Off, or not installed: Hoshi copies the file with ffmpeg instead.</summary>
    public bool UseMkvPropEdit { get; set; } = true;

    /// <summary>Empty = look for mkvpropedit on the PATH and in the usual install folders.</summary>
    public string MkvPropEditPath { get; set; } = string.Empty;

    /// <summary>Empty = a file in Jellyfin's data folder. Point at ~/.convert_to_stereo_state.json to share the script's memory.</summary>
    public string StateFilePath { get; set; } = string.Empty;

    /// <summary>Empty = a "samples" folder in Jellyfin's data folder.</summary>
    public string SampleFolder { get; set; } = string.Empty;

    /// <summary>Play the Hoshi chirps in the browser when a run finishes.</summary>
    public bool DashboardSounds { get; set; }
}
