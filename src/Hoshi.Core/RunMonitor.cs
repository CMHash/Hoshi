namespace Hoshi.Core;

public sealed record LogLine(DateTime TimeUtc, string Chip, string Color, string Text);
public sealed record ActiveFileInfo(string Name, double Percent, double GbWritten, double MbPerSec);

public sealed record MonitorSnapshot(
    bool Running, string Mode, bool DryRun, string Profile, DateTime? StartedUtc,
    int Total, int Done, double Percent, IReadOnlyList<ActiveFileInfo> Active,
    IReadOnlyList<LogLine> Log, string Stardate);

/// <summary>Live, thread-safe state of the current run: what the dashboard polls.</summary>
public sealed class RunMonitor
{
    private const int MaxLog = 400;
    private readonly object _l = new();
    private readonly List<LogLine> _log = new();
    private readonly Dictionary<string, ActiveFileInfo> _active = new();
    private bool _running; private string _mode = ""; private bool _dry; private string _profile = "";
    private DateTime? _started; private int _total, _done;

    public void Begin(string mode, string profile, bool dryRun)
    {
        lock (_l)
        {
            _running = true; _mode = mode; _profile = profile; _dry = dryRun;
            _started = DateTime.UtcNow; _total = 0; _done = 0; _active.Clear(); _log.Clear();
        }
    }

    public void SetTotal(int total) { lock (_l) _total = total; }
    public void End() { lock (_l) { _running = false; _active.Clear(); } }

    public void Log(string chip, string color, string text)
    {
        lock (_l)
        {
            _log.Add(new LogLine(DateTime.UtcNow, chip, color, text));
            if (_log.Count > MaxLog) _log.RemoveRange(0, _log.Count - MaxLog);
        }
    }

    public void FileStarted(string name) { lock (_l) _active[name] = new ActiveFileInfo(name, 0, 0, 0); }

    public void FileProgress(string name, FfProgress p)
    {
        lock (_l) _active[name] = new ActiveFileInfo(name, p.Percent, p.BytesWritten / 1e9, p.MbPerSec);
    }

    public void FileFinished(string name) { lock (_l) { _active.Remove(name); _done++; } }

    /// <summary>Overall percent: finished files plus the fractional progress of the active ones.</summary>
    public double Percent()
    {
        lock (_l)
        {
            if (_total <= 0) return 0;
            double partial = _active.Values.Sum(a => a.Percent / 100.0);
            return Math.Clamp((_done + partial) / _total * 100.0, 0, 100);
        }
    }

    public MonitorSnapshot Snapshot()
    {
        lock (_l)
        {
            double partial = _active.Values.Sum(a => a.Percent / 100.0);
            double pct = _total > 0 ? Math.Clamp((_done + partial) / _total * 100.0, 0, 100) : 0;
            return new MonitorSnapshot(_running, _mode, _dry, _profile, _started, _total, _done, Math.Round(pct, 1),
                _active.Values.ToList(), _log.TakeLast(200).ToList(), Stardate.Now());
        }
    }
}

public static class Stardate
{
    /// <summary>YYMMDD.d: the real date plus how far through the day it is (.0 midnight, .5 noon, .9 late evening).
    /// 2 Dec 2026 at 11:18 is 261202.4. Uses the server's local time.</summary>
    public static string Now() => At(DateTime.Now);

    public static string At(DateTime now)
    {
        int seconds = now.Hour * 3600 + now.Minute * 60 + now.Second;
        return $"{now:yyMMdd}.{(int)(seconds / 86400.0 * 10)}";
    }
}
