using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;

namespace Poe2Frens.DropWatcher;

/// <summary>
/// The named pipe the agents read from. Out only: the service writes lines, and never reads what a client sends. Any
/// signed-in user may connect and read; only the service itself can create the pipe's instances.
/// </summary>
sealed class PipeServer : IDisposable
{
    readonly List<Client> _clients = [];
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
                var client = new Client(pipe);
                client.Send(Hello());
                _clients.Add(client);
                _ = client.RunAsync().ContinueWith(_ => { lock (_clients) _clients.Remove(client); }, TaskScheduler.Default);
            }
        }
    }

    /// <summary>Sends a line to every connected agent, without waiting for any: ETW's thread calls this. An agent that went
    /// away, or stopped reading, is dropped.</summary>
    public void Broadcast(string line)
    {
        lock (_clients)
        {
            foreach (var client in _clients) client.Send(line);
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

    /// <summary>One agent: its lines wait in a queue of its own and are written one after the other, so an agent that hangs
    /// holds up nobody else.</summary>
    sealed class Client(NamedPipeServerStream pipe)
    {
        readonly Channel<string> _lines = Channel.CreateBounded<string>(1000);

        public void Send(string line)
        {
            if (!_lines.Writer.TryWrite(line)) Close();   // a thousand lines unread: it hangs. It connects again when it can
        }

        public async Task RunAsync()
        {
            try
            {
                await foreach (var line in _lines.Reader.ReadAllAsync())
                {
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
                    await pipe.FlushAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
            finally { Close(); }
        }

        /// <summary>Ends the queue and the pipe, and with it a write that waits.</summary>
        public void Close()
        {
            _lines.Writer.TryComplete();
            pipe.Dispose();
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
            foreach (var client in _clients) client.Close();
            _clients.Clear();
        }
    }
}
