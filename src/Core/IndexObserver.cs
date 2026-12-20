using System.Diagnostics;
using System.IO;

namespace AntigravityCleaner;

// A filesystem event means "look again". No event, filename or timeout can authorize cleanup.
internal sealed class IndexObserver : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly object _gate = new();
    private long? _first;
    private long _last, _next;
    private bool _fault;

    internal IndexObserver(string directory, string hubFile = "agyhub_summaries_proto.pb")
    {
        SafeDeleter.CheckAncestors(directory);
        _watcher = new FileSystemWatcher(directory)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = false
        };
        _watcher.Filters.Add("conversation_summaries.db");
        _watcher.Filters.Add("conversation_summaries.db-wal");
        _watcher.Filters.Add(hubFile);
        _watcher.Changed += OnChange;
        _watcher.Created += OnChange;
        _watcher.Deleted += OnChange;
        _watcher.Renamed += OnChange;
        _watcher.Error += (_, _) => { lock (_gate) _fault = true; };
        try { _watcher.EnableRaisingEvents = true; }
        catch { _watcher.Dispose(); throw; }
    }

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        lock (_gate)
        {
            _last = Environment.TickCount64;
            _first ??= _last;
        }
    }

    internal bool Failed { get { lock (_gate) return _fault; } }
    internal bool Pending { get { lock (_gate) return _first.HasValue; } }
    internal void ResetPending() { lock (_gate) _first = null; }

    internal bool Take(long? tick = null)
    {
        lock (_gate)
        {
            long now = tick ?? Environment.TickCount64;
            if (_first is not long first || now < _next || (now - _last < 1500 && now - first < 15000))
                return false;
            _first = null;
            _next = now + 15000;
            return true;
        }
    }

    public void Dispose() => _watcher.Dispose();

    internal static int Observe(CleanerEngine engine, TimeSpan duration)
    {
        var timer = Stopwatch.StartNew();
        using var observer = new IndexObserver(engine.AgyDir, Path.GetFileName(engine.HubPath));
        int samples = 0, unavailable = 0, observed = 0;
        // This observer has no Apply or scheduler entry point.
        do
        {
            if (samples == 0 || observer.Take() || observer.Failed)
            {
                var scan = engine.ObserveOnly();
                samples++;
                if (scan.ObservationLimited) unavailable++;
                observed = scan.MissingRoots.Count(r => r.Observation != "unknown");
            }
            if (observer.Failed) break;
            Thread.Sleep(500);
        }
        while (timer.Elapsed < duration);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            { samples, unavailable, observed, watcherError = observer.Failed, deleted = 0 }));
        return observer.Failed || unavailable > 0 ? 1 : 0;
    }
}

public sealed partial class CleanerEngine
{
    internal ScanResult ObserveOnly() => ScanCore(new CleanupOptions
    {
        AutoMode = true, IncludeOrphans = false, IncludeUpdater = false, IncludeCaches = false,
        IncludeSubagents = false, IncludeVacuum = false, GraceMinutes = 0
    }, bypassParseCache: true, persistHistory: true);
}
