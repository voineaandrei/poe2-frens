namespace Poe2Frens.Agent;

/// <summary>
/// Tells the agent when config.json changes on disk (edited by hand), so the settings are read at startup and kept in
/// memory instead of being read again and again. Editors save in bursts (or write a temp file and rename it), so the
/// events are gathered for a moment and reported once, on the UI thread.
/// </summary>
sealed class ConfigWatcher : IDisposable
{
    readonly FileSystemWatcher _watcher;
    readonly System.Windows.Forms.Timer _settle = new() { Interval = 400 };
    // The watcher's events come on a thread-pool thread: the timer must be started on the UI thread.
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    bool _disposed;

    public ConfigWatcher(Action changed)
    {
        _settle.Tick += (_, _) => { _settle.Stop(); changed(); };
        Directory.CreateDirectory(AppPaths.Root);
        _watcher = new FileSystemWatcher(AppPaths.Root, Path.GetFileName(AppPaths.ConfigFile))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
        };
        _watcher.Changed += (_, _) => Poke();
        _watcher.Created += (_, _) => Poke();
        _watcher.Renamed += (_, _) => Poke();
        _watcher.Error += (_, e) => { Log.Warn($"config.json watcher: {e.GetException().Message}"); Poke(); };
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
