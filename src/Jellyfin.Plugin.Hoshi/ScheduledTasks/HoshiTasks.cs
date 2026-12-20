using Jellyfin.Plugin.Hoshi.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Hoshi.ScheduledTasks;

/// <summary>Nightly scan: add the new audio to videos that don't have it yet.</summary>
public class HoshiScanTask : IScheduledTask
{
    private readonly HoshiService _service;

    public HoshiScanTask(HoshiService service) => _service = service;

    public string Name => "Hoshi: add stereo audio to surround videos";
    public string Key => "HoshiScan";
    public string Category => "Hoshi";
    public string Description =>
        "Scans the chosen libraries and adds dialogue-friendly 2.0 (and optionally 2.1) audio tracks. "
        + "Originals are kept. It also corrects the default audio track and, if chosen, the default subtitles of files that "
        + "were processed earlier. Runs as a simulation until Simulation mode is switched off in the Hoshi settings.";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.RunScheduledAsync(redo: false, progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
        };
    }
}

/// <summary>Rebuilds the generated tracks on files that were already processed (e.g. after choosing another profile).
/// No default trigger: run it by hand from Scheduled Tasks, or give it a schedule yourself.</summary>
public class HoshiRedoTask : IScheduledTask
{
    private readonly HoshiService _service;

    public HoshiRedoTask(HoshiService service) => _service = service;

    public string Name => "Hoshi: rebuild generated tracks (redo)";
    public string Key => "HoshiRedo";
    public string Category => "Hoshi";
    public string Description =>
        "Rebuilds the 2.0 / 2.1 tracks Hoshi made earlier, using the profile currently chosen in the Hoshi settings. "
        + "The original tracks are never touched.";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.RunScheduledAsync(redo: true, progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
}
