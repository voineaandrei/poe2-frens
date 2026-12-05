using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace Poe2Frens.DropWatcher;

/// <summary>
/// Listens to every file open on the PC (ETW, Microsoft-Windows-Kernel-File, the Create event) and passes on only the
/// opens of our sound files, as <c>open</c> lines. Tested 2026-12-05 (demo\etw-probe): every drop seen, two drops
/// 0.3 s apart included, for ~0.02% of one core.
/// </summary>
sealed class FileOpenWatcher(Action<string> send, Action<string?>? state = null) : IDisposable
{
    static readonly Guid KernelFile = new("EDD08927-9CC4-4E65-B970-C2560FB5C289");
    const ulong CreateKeyword = 0x80;   // KERNEL_FILE_KEYWORD_CREATE: only the opens, not reads or writes
    const int CreateEventId = 12;
    const string SessionName = "Poe2Frens-DropWatcher";
    static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    TraceEventSession? _session;
    volatile bool _disposed;

    /// <summary>Listens until stopped. If the session can't start (or stops by itself), says why and tries again.</summary>
    public void Run(CancellationToken stop)
    {
        while (!_disposed && !stop.IsCancellationRequested)
        {
            try
            {
                // A session left by a crash has the same name: TraceEventSession takes it over.
                using var session = new TraceEventSession(SessionName) { StopOnDispose = true };
                _session = session;
                session.EnableProvider(KernelFile, TraceEventLevel.Informational, CreateKeyword);
                var parser = new RegisteredTraceEventParser(session.Source);
                parser.All += OnEvent;
                state?.Invoke(null);
                session.Source.Process();   // until the session stops
                if (_disposed || stop.IsCancellationRequested) return;
                state?.Invoke("the ETW session stopped");
            }
            catch (Exception ex) when (!_disposed)
            {
                state?.Invoke($"can't listen to file opens: {ex.Message}");
            }
            finally { _session = null; }
            stop.WaitHandle.WaitOne(RetryAfter);
        }
    }

    void OnEvent(TraceEvent e)
    {
        if ((int)e.ID != CreateEventId || e.PayloadByName("FileName") is not string path) return;
        // \Device\HarddiskVolume3\...\poe2frens_divine_orb.wav: only the name matters.
        var file = path[(path.LastIndexOf('\\') + 1)..];
        if (!WatcherProtocol.IsOurSoundFile(file)) return;
        send(WatcherProtocol.Write(new WatcherMessage("open", At: e.TimeStamp.ToUniversalTime(), File: file, Pid: e.ProcessID)));
    }

    public void Dispose()
    {
        _disposed = true;
        _session?.Stop();
    }
}
