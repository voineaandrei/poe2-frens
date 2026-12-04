using System.Diagnostics;

namespace Poe2Frens.Agent;

/// <summary>
/// Knows whether PoE2 is running from events, not by looking every few seconds. The start comes from the game log
/// (the game writes "***** LOG FILE OPENING *****" as it starts), the end from Windows (the game's process exits).
/// Only when there's no game log to follow (not found yet, or turned off) does it look for the game once a minute.
/// Everything happens on the UI thread.
/// </summary>
sealed class GameMonitor : IDisposable
{
    static readonly TimeSpan WithoutLog = TimeSpan.FromMinutes(1);
    static readonly TimeSpan QuickTry = TimeSpan.FromSeconds(5);

    readonly Func<bool> _logFollowed;
    readonly System.Windows.Forms.Timer _lookAgain = new();
    // Exited comes on a thread-pool thread; like everywhere in the agent, it's posted to the UI thread's context.
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    Process? _game;
    int _quickTries;
    bool _disposed;

    /// <summary>The game started (true) or closed (false).</summary>
    public event Action<bool>? Changed;

    public bool Running => _game is not null;

    public GameMonitor(Func<bool> logFollowed)
    {
        _logFollowed = logFollowed;
        _lookAgain.Tick += (_, _) => { _lookAgain.Stop(); Look(); };
    }

    /// <summary>At startup the game may already run.</summary>
    public void Start() => Look();

    /// <summary>The game log says the game is starting: find its process (it may take a moment).</summary>
    public void LogSaysStarted()
    {
        if (_game is not null) return;
        _quickTries = 3;
        Look();
    }

    /// <summary>Whether the game log is followed may have changed (settings): look again if needed.</summary>
    public void Recheck()
    {
        if (_game is null && !_lookAgain.Enabled) Look();
    }

    void Look()
    {
        if (_game is not null) return;
        if (GameWatcher.FindPoe2() is { } process)
        {
            Attach(process);
            return;
        }
        if (_quickTries > 0)
        {
            _quickTries--;
            Arm(QuickTry);
        }
        else if (!_logFollowed())
            Arm(WithoutLog);   // nothing will tell us when the game starts
    }

    void Attach(Process process)
    {
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => _ui.Post(_ => OnExited(process), null);
            if (process.HasExited) { process.Dispose(); Look(); return; }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No right to wait for it: the game ended already, or we can't watch it. Look again later.
            process.Dispose();
            Arm(WithoutLog);
            return;
        }
        _game = process;
        _quickTries = 0;
        _lookAgain.Stop();
        Log.Info("PoE2 started.");
        Changed?.Invoke(true);
    }

    void OnExited(Process process)
    {
        if (_disposed || !ReferenceEquals(process, _game)) return;
        _game = null;
        process.Dispose();
        Log.Info("PoE2 closed.");
        Changed?.Invoke(false);
        if (!_logFollowed()) Arm(WithoutLog);
    }

    void Arm(TimeSpan wait)
    {
        _lookAgain.Stop();
        _lookAgain.Interval = (int)wait.TotalMilliseconds;
        _lookAgain.Start();
    }

    public void Dispose()
    {
        _disposed = true;
        _lookAgain.Dispose();
        _game?.Dispose();
    }
}
