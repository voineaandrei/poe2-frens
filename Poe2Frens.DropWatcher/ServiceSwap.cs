namespace Poe2Frens.DropWatcher;

/// <summary>What <see cref="ServiceSwap"/> needs from Windows' services (the tests have their own).</summary>
interface IWatcherService
{
    bool Exists { get; }
    /// <summary>Stops it and waits; does nothing when it's stopped.</summary>
    void Stop();
    /// <summary>Creates the service, or sets an existing one up again.</summary>
    void Configure();
    /// <summary>Starts it and waits; does nothing when it runs.</summary>
    void Start();
}

/// <summary>
/// Puts a new exe in the service's place. The new one is copied next to the old one while that still runs, so the
/// service is stopped only for two renames. If a step fails, the previous exe comes back and the service is started
/// again: a failed update never leaves the player without a drop watcher that worked.
/// </summary>
static class ServiceSwap
{
    /// <summary>A file the stopped service just let go of, or one an antivirus scans, can stay locked for a moment.</summary>
    static readonly TimeSpan LockedFor = TimeSpan.FromSeconds(5);

    /// <param name="self">The exe to install.</param>
    /// <param name="installed">Where the service's exe belongs.</param>
    /// <exception cref="InvalidOperationException">It failed: why, and whether the previous one runs again.</exception>
    public static void Install(string self, string installed, IWatcherService service, TimeSpan? lockedFor = null)
    {
        var patience = lockedFor ?? LockedFor;
        string fresh = installed + ".new", previous = installed + ".old";
        var existed = service.Exists;
        var newFile = !Path.GetFullPath(self).Equals(Path.GetFullPath(installed), StringComparison.OrdinalIgnoreCase);
        var movedAway = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            if (newFile) Retry(() => CopyContent(self, fresh), patience);
            if (existed) service.Stop();
            if (newFile)
            {
                if (File.Exists(installed))
                {
                    Retry(() => File.Move(installed, previous, overwrite: true), patience);
                    movedAway = true;
                }
                Retry(() => File.Move(fresh, installed), patience);
            }
            service.Configure();
            service.Start();
        }
        catch (Exception ex)
        {
            if (!existed) throw;
            try
            {
                if (movedAway)
                {
                    service.Stop();   // the new one may have started, only too slowly
                    Retry(() => File.Move(previous, installed, overwrite: true), patience);
                }
                service.Start();
            }
            catch (Exception again)
            {
                throw new InvalidOperationException($"{Why(ex)} The previous one didn't start again either ({Why(again)}). Restart the PC, then reinstall it from the menu.");
            }
            throw new InvalidOperationException($"{Why(ex)} The previous one runs again.");
        }
        finally
        {
            TryDelete(fresh);
            if (File.Exists(installed)) TryDelete(previous);   // otherwise it's the only copy left
        }
    }

    /// <summary>Only the bytes. File.Copy also brings Windows' encryption (EFS) from the agent's folder: the service's
    /// account can't read such a file, and Windows refuses to start it ("Access is denied").</summary>
    static void CopyContent(string from, string to)
    {
        File.Delete(to);   // one left by a failed install would keep its attributes
        using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            source.CopyTo(target);
        if (File.GetAttributes(to).HasFlag(FileAttributes.Encrypted)) File.Decrypt(to);   // the folder itself is encrypted
    }

    /// <summary>"Cannot start service X on computer '.'." says nothing; the exception inside it says why.</summary>
    public static string Why(Exception ex) => ex.GetBaseException().Message;

    public static void Retry(Action action, TimeSpan? lockedFor = null)
    {
        var until = DateTime.UtcNow + (lockedFor ?? LockedFor);
        while (true)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < until) { Thread.Sleep(250); }
        }
    }

    static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // the next install overwrites it
    }
}
