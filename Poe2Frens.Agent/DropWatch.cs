using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Poe2Frens.Agent;

/// <summary>
/// The agent's side of the drop watcher service (Poe2Frens.DropWatcher, next to the agent's exe): a Windows service
/// that tells the agent each time a process opens one of the filter copy's sound files. It needs admin rights to
/// listen to Windows' file events (ETW), which the agent doesn't have, so the user installs it once (an admin prompt).
/// This is the only way the agent sees drops. The agent keeps the pipe open and reads; it reconnects if the service
/// restarts. Of the opens, only the game's count (<see cref="GameWatcher.IsPoe2Process"/>).
/// </summary>
sealed class DropWatch : IDisposable
{
    /// <summary>The service's exe shipped with the agent: what an install or an update copies to Program Files.</summary>
    public static string LocalExe => Path.Combine(AppContext.BaseDirectory, WatcherProtocol.ExeName);

    /// <summary>The service is installed (whether it runs or not).</summary>
    public static bool Installed
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{WatcherProtocol.ServiceName}");
            return key is not null;
        }
    }

    /// <summary>The service is installed but doesn't run: only an admin can start it (a reinstall does, or a restart of the PC).</summary>
    public static bool Stopped
    {
        get
        {
            try
            {
                using var service = new ServiceController(WatcherProtocol.ServiceName);
                return service.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; }   // not installed, or Windows doesn't say
        }
    }

    /// <summary>The drop watcher's line in the menu.</summary>
    public static string StateText(bool installed, bool connected, bool stopped, string? error, Version? version, int drops) =>
        !installed ? "Drop watcher: not installed, so drops aren't counted"
        : connected ? error is not null ? $"Drop watcher: {error}" : $"Drop watcher: on (v{version?.ToString(3)}), {drops} drop{(drops == 1 ? "" : "s")} seen"
        : stopped ? "Drop watcher: stopped, so drops aren't counted. Reinstall it"
        : "Drop watcher: installed, but not answering";

    /// <summary>The version of the service shipped with the agent, or null without it (a dev build).</summary>
    public static Version? Bundled =>
        File.Exists(LocalExe) && Version.TryParse(FileVersionInfo.GetVersionInfo(LocalExe).FileVersion, out var v)
            ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))   // "0.1.0.0" → 0.1.0, as the service says it (0.1.0.0 > 0.1.0 otherwise)
            : null;

    static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2), MaxRetry = TimeSpan.FromSeconds(60);

    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _retryNow = new(0, 1);
    Task? _loop;

    /// <summary>The game opened one of our sound files (its name), at that time (UTC): a drop. On the UI thread.</summary>
    public event Action<string, DateTime>? GameOpened;
    /// <summary>Connected, the version or the error changed. On the UI thread.</summary>
    public event Action? StateChanged;

    public bool Connected { get; private set; }
    public Version? ServiceVersion { get; private set; }
    /// <summary>Why the service can't listen to file opens, while it can't.</summary>
    public string? ServiceError { get; private set; }

    /// <summary>Connects (again) if it isn't: at startup and after an install, without the rest of a wait between two
    /// tries. Does nothing while connected. On the UI thread.</summary>
    public void Start()
    {
        if (_stop.IsCancellationRequested) return;
        if (_loop is { IsCompleted: false })
        {
            if (!Connected && _retryNow.CurrentCount == 0) _retryNow.Release();
            return;
        }
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    async Task RunAsync(CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            // Not installed: nothing to wait for. Start() is called again after an install.
            if (!Installed) { SetState(false, null, null); return; }
            try
            {
                using var pipe = new NamedPipeClientStream(".", WatcherProtocol.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(5000, stop);
                failures = 0;
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                while (await reader.ReadLineAsync(stop) is { } line) Handle(line);
                Log.Info("Drop watcher: the service closed the connection.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is System.TimeoutException or IOException or UnauthorizedAccessException)
            {
                if (failures == 0) Log.Warn($"Drop watcher: can't reach the service ({ex.Message}).");
            }
            SetState(false, ServiceVersion, ServiceError);
            try { await _retryNow.WaitAsync(ServerApi.Backoff(++failures, FirstRetry, MaxRetry), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    void Handle(string line)
    {
        if (WatcherProtocol.Read(line) is not { } message) return;
        switch (message.Type)
        {
            case "hello":
                var version = Version.TryParse(message.Version, out var v) ? v : null;
                if (message.Error is { } error) Log.Warn($"Drop watcher v{message.Version}: {error}");
                else Log.Info($"Drop watcher v{message.Version}: listening.");
                SetState(true, version, message.Error);
                break;
            case "open" when message.File is { } file && message.At is { } at:
                // Antivirus, the indexer or the agent itself open the files too: only the game's opens are drops.
                if (GameWatcher.IsPoe2Process(message.Pid)) _ui.Post(_ => GameOpened?.Invoke(file, at), null);
                break;
        }
    }

    void SetState(bool connected, Version? version, string? error) => _ui.Post(_ =>
    {
        if (connected == Connected && version == ServiceVersion && error == ServiceError) return;
        Connected = connected;
        ServiceVersion = version;
        ServiceError = error;
        StateChanged?.Invoke();
    }, null);

    /// <summary>
    /// Runs the shipped service exe with <paramref name="verb"/> (install or uninstall) as administrator: Windows asks
    /// the user. Returns null when done, else why not (also when the user said no).
    /// </summary>
    public static async Task<string?> RunAsAdminAsync(string verb)
    {
        if (!File.Exists(LocalExe)) return $"{WatcherProtocol.ExeName} isn't next to the agent.";
        var result = Path.Combine(Path.GetTempPath(), $"poe2frens-dropwatcher-{Guid.NewGuid():N}.txt");
        try
        {
            var start = new ProcessStartInfo(LocalExe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            start.ArgumentList.Add(verb);
            start.ArgumentList.Add(result);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            var message = File.Exists(result) ? File.ReadAllText(result).Trim() : "";
            return process.ExitCode == 0 ? null : message.Length > 0 ? message : $"it ended with code {process.ExitCode}";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "you said no to the admin prompt.";
        }
        finally
        {
            try { File.Delete(result); } catch (IOException) { }
        }
    }

    public void Dispose() => _stop.Cancel();
}
