using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Poe2Frens.DropWatcher;

/// <summary>
/// The named pipe the agents read from. Out only: the service writes lines, and never reads what a client sends. Any
/// signed-in user may connect and read; only the service itself can create the pipe's instances.
/// </summary>
sealed class PipeServer : IDisposable
{
    readonly List<NamedPipeServerStream> _clients = [];
    string? _error = "starting";
    bool _disposed;

    /// <summary>Accepts agents, one after the other, until stopped. Each one gets the hello line first.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try { pipe = Create(); }
            catch (IOException)
            {
                // All instances busy, or the name is taken: try again in a moment.
                await Task.Delay(TimeSpan.FromSeconds(5), stop).ContinueWith(_ => { });
                continue;
            }
            try { await pipe.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException) { pipe.Dispose(); return; }
            catch (IOException) { pipe.Dispose(); continue; }
            lock (_clients)
            {
                if (_disposed) { pipe.Dispose(); return; }
                if (Send(pipe, Hello())) _clients.Add(pipe);
                else pipe.Dispose();
            }
        }
    }

    /// <summary>Sends a line to every connected agent; an agent that went away is dropped.</summary>
    public void Broadcast(string line)
    {
        lock (_clients)
        {
            foreach (var pipe in _clients.ToList())
            {
                if (Send(pipe, line)) continue;
                pipe.Dispose();
                _clients.Remove(pipe);
            }
        }
    }

    /// <summary>Null when ETW is listened to; why not otherwise. Every agent is told when it changes.</summary>
    public void SetError(string? error)
    {
        lock (_clients)
        {
            if (error == _error) return;
            _error = error;
        }
        Broadcast(Hello());
    }

    string Hello() => WatcherProtocol.Write(new WatcherMessage("hello", Version: Installer.Version, Error: _error));

    static bool Send(NamedPipeServerStream pipe, string line)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            pipe.Write(bytes);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    static NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        // Agents: read, and what a client needs to open a pipe; not CreateNewInstance, so no one else can serve this name.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.Read | PipeAccessRights.Synchronize | PipeAccessRights.WriteAttributes, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(WatcherProtocol.PipeName, PipeDirection.Out, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public void Dispose()
    {
        lock (_clients)
        {
            _disposed = true;
            foreach (var pipe in _clients) pipe.Dispose();
            _clients.Clear();
        }
    }
}
