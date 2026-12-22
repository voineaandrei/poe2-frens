namespace Poe2Frens.Agent;

/// <summary>What the player is told on screen about the drop watcher, until it's solved or hidden.</summary>
enum WatcherNotice
{
    None,
    /// <summary>The service is installed but doesn't run: no drops are counted.</summary>
    Stopped,
    /// <summary>It runs, but this agent brought a newer one.</summary>
    Outdated,
}

/// <summary>
/// Decides which notice about the drop watcher stays on screen (<see cref="WatcherNoticeForm"/> shows it). A service that
/// was never installed gets none: not everyone wants it, and the menu says so. No window and no clock here, for the tests.
/// </summary>
sealed class WatcherNotices
{
    /// <summary>How long the service has to be stopped before it's said: a restart, or Windows still starting its
    /// services at sign-in, isn't worth a warning.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);

    DateTime? _stoppedSince;
    bool _hidStopped, _hidOutdated;

    public WatcherNotice Current { get; private set; }

    /// <summary>When to look again although nothing changed: the service is stopped, but not for long enough yet.</summary>
    public DateTime? LookAgainAt { get; private set; }

    /// <param name="stopped">Installed, but Windows says it's stopped.</param>
    /// <param name="outdated">The agent's own copy is newer than the installed one.</param>
    /// <param name="busy">An install, start or uninstall runs: it stops the service itself, so what's on screen stays as it is.</param>
    /// <param name="playing">The game runs: an update can wait for its end, a stopped service can't.</param>
    public WatcherNotice Update(bool stopped, bool outdated, bool busy, bool playing, DateTime now)
    {
        LookAgainAt = null;
        if (busy)
        {
            _stoppedSince = null;   // the time it was stopped for the install doesn't count
            return Current;
        }
        if (!stopped)
        {
            _stoppedSince = null;
            _hidStopped = false;   // it runs again: the next stop is a new one
            return Current = outdated && !playing && !_hidOutdated ? WatcherNotice.Outdated : WatcherNotice.None;
        }
        _stoppedSince ??= now;
        if (_hidStopped) return Current = WatcherNotice.None;
        if (Current != WatcherNotice.Stopped && now - _stoppedSince < Grace)
        {
            LookAgainAt = _stoppedSince + Grace;
            // Right after a failed update it still counts as stopped for a moment: the notice (and why it failed) stays.
            return Current = outdated ? Current : WatcherNotice.None;
        }
        return Current = WatcherNotice.Stopped;
    }

    /// <summary>What the notice says, and what its button does (null: the agent has no service exe to do it with).</summary>
    /// <param name="problem">Why the last try from the notice or the menu failed.</param>
    public static (string Title, string Text, string? Action) Words(WatcherNotice notice, Version? bundled, Version? installed, string? problem)
    {
        var newer = DropWatch.IsNewer(bundled, installed);
        var (title, text, action) = notice == WatcherNotice.Stopped
            ? ("The drop watcher isn't running", "Your drops aren't counted until it runs again.", newer ? "Update and start" : "Start")
            : ("The drop watcher needs an update", $"This agent brought v{bundled?.ToString(3)}; you have v{installed?.ToString(3)}, which counts your drops until then.", "Update");
        text += bundled is null ? " Restart the PC to start it." : " Windows asks for your permission.";
        if (problem is not null) text += $"\n\nThe last try failed: {problem}";
        return (title, text, bundled is null ? null : action);
    }

    /// <summary>The player closed it: a stopped service is said again only after it ran, a newer one at the agent's next start.</summary>
    public void Hide()
    {
        if (Current == WatcherNotice.Stopped) _hidStopped = true;
        if (Current == WatcherNotice.Outdated) _hidOutdated = true;
        Current = WatcherNotice.None;
    }
}
