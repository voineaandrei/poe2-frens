namespace Poe2Frens.Agent;

/// <summary>
/// Tells the agent when files in a folder change on disk: config.json (edited by hand), the game's settings and item
/// filters. Read once and kept in memory, instead of being read again and again. Programs save in bursts (or write a
/// temp file and rename it), so the events are gathered for a moment and reported once, on the UI thread.
/// </summary>
sealed class FileWatcher : IDisposable
{
    readonly FileSystemWatcher _watcher;
    readonly System.Windows.Forms.Timer _settle;
    // The watcher's events come on a thread-pool thread: the timer must be started on the UI thread.
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    bool _disposed;

    /// <param name="folder">Must exist.</param>
    /// <param name="patterns">File name patterns, e.g. "config.json" or "*.filter"; none = every file.</param>
    public FileWatcher(string folder, IEnumerable<string> patterns, Action changed, int settleMs = 400)
    {
        _settle = new System.Windows.Forms.Timer { Interval = settleMs };
        _settle.Tick += (_, _) => { _settle.Stop(); changed(); };
        _watcher = new FileSystemWatcher(folder)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
        };
        foreach (var pattern in patterns) _watcher.Filters.Add(pattern);
        _watcher.Changed += (_, _) => Poke();
        _watcher.Created += (_, _) => Poke();
        _watcher.Renamed += (_, _) => Poke();
        _watcher.Deleted += (_, _) => Poke();
        _watcher.Error += (_, e) => { Log.Warn($"File watcher on {folder}: {e.GetException().Message}"); Poke(); };
        _watcher.EnableRaisingEvents = true;
    }

    void Poke() => _ui.Post(_ =>
    {
        if (_disposed) return;
        _settle.Stop();
        _settle.Start();
    }, null);

    public void Dispose()
    {
        _disposed = true;
        _watcher.Dispose();
        _settle.Dispose();
    }
}
