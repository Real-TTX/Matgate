using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace Matgate.Agent;

// Frames over a pipe: [4 bytes length, little endian][one agent message as on the WebSocket].
internal sealed class FramePipe(Stream stream) : IDisposable
{
    private const int MaxFrame = 2 * AgentWire.MaxMessageBytes;
    private readonly SemaphoreSlim _write = new(1, 1);

    public async Task SendAsync(AgentFrame frame)
    {
        var body = AgentWire.Encode(frame);
        var length = BitConverter.GetBytes(body.Length);
        await _write.WaitAsync();
        try
        {
            await stream.WriteAsync(length);
            await stream.WriteAsync(body);
        }
        finally
        {
            _write.Release();
        }
    }

    // In order: whoever calls this waits until the frame is in the pipe (input must not overtake itself).
    public void Send(AgentFrame frame) => SendAsync(frame).GetAwaiter().GetResult();

    // Null when the other side is gone.
    public async Task<AgentFrame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var header = new byte[4];
        try
        {
            await stream.ReadExactlyAsync(header, cancellationToken);
            var length = BitConverter.ToInt32(header);
            if (length is < 6 or > MaxFrame)
            {
                return null;
            }

            var body = new byte[length];
            await stream.ReadExactlyAsync(body, cancellationToken);
            return AgentWire.Decode(body);
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or ObjectDisposedException or InvalidDataException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        stream.Dispose();
        _write.Dispose();
    }
}

// The agent's end of a helper process (see SessionNative): starts it, talks to it through a named pipe only it
// and the helper may open, asks it things (requests with answers) and hears from it (events). When the helper
// ends - its session went away - whatever waited for an answer fails, and onExit says so.
internal sealed class HostLink : IDisposable
{
    private readonly string _role;
    private readonly Func<string, Process> _start;
    private readonly SecurityIdentifier? _peer;
    private readonly Action<AgentFrame> _onEvent;
    private readonly Action _onExit;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<AgentFrame>> _pending = new();
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private FramePipe? _pipe;
    private Process? _process;
    private long _nextId;

    // `start` gets the helper's arguments and starts it; `peer` is the account the helper runs as, when it is
    // not this process's own.
    public HostLink(string role, Func<string, Process> start, SecurityIdentifier? peer, Action<AgentFrame> onEvent, Action onExit)
    {
        _role = role;
        _start = start;
        _peer = peer;
        _onEvent = onEvent;
        _onExit = onExit;
    }

    public bool IsRunning => _pipe is not null && _process is { HasExited: false };

    // The session the helper runs in (-1 when there is none).
    public int Session
    {
        get
        {
            try
            {
                return _process is { HasExited: false } process ? process.SessionId : -1;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }

    public async Task EnsureStartedAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            if (IsRunning)
            {
                return;
            }

            Stop();
            var name = $"matgate-agent-{_role}-{Guid.NewGuid():N}";
            // Windows: a pipe only this account and the helper's may open. Elsewhere a socket of this user's own -
            // the helper is the same user (root, where the agent is the system's service).
            var server = OperatingSystem.IsWindows()
                ? NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security())
                : new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Process process;
            try
            {
                process = _start($"session-host --role {_role} --pipe {name}");
            }
            catch
            {
                server.Dispose();
                throw;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var connected = server.WaitForConnectionAsync(timeout.Token);
            var ended = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connected, ended) != connected || !connected.IsCompletedSuccessfully)
            {
                server.Dispose();
                TryKill(process);
                throw new InvalidOperationException($"The {_role} helper did not start on this machine.");
            }

            // The other end must be the process just started, not anyone else who found the name.
            if (OperatingSystem.IsWindows() && (!GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out var client) || client != process.Id))
            {
                server.Dispose();
                TryKill(process);
                throw new InvalidOperationException($"The {_role} helper could not be verified.");
            }

            _process = process;
            _pipe = new FramePipe(server);
            var pipe = _pipe;
            _ = Task.Run(() => ReadAsync(pipe));
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task<AgentFrame> RequestAsync(string op, JsonObject data, ReadOnlyMemory<byte> payload = default, TimeSpan? timeout = null)
    {
        var pipe = _pipe ?? throw new InvalidOperationException($"The {_role} helper is not running.");
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<AgentFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            await pipe.SendAsync(new AgentFrame { Id = id, Kind = "req", Op = op, Data = data, Payload = payload });
            var response = await answer.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(20));
            return response.Error is { } error ? throw new InvalidOperationException(error) : response;
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"The {_role} helper did not answer.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException($"The {_role} helper has ended.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    // An event to the helper, in order with every other one.
    public void Post(string op, JsonObject data, ReadOnlyMemory<byte> payload = default)
    {
        try
        {
            _pipe?.Send(new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload });
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // Gone; ReadAsync notices and reports it.
        }
    }

    private async Task ReadAsync(FramePipe pipe)
    {
        try
        {
            while (await pipe.ReceiveAsync(CancellationToken.None) is { } frame)
            {
                if (frame.Kind == "res")
                {
                    if (_pending.TryRemove(frame.Id, out var waiting))
                    {
                        waiting.TrySetResult(frame);
                    }
                }
                else if (frame.Op == "host.log")
                {
                    AgentLog.Write($"{_role} helper: {frame.Text("text")}");
                }
                else
                {
                    try
                    {
                        _onEvent(frame);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        AgentLog.Write($"{_role} helper event: {exception.Message}");
                    }
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_pipe, pipe))
            {
                _pipe = null;
            }

            pipe.Dispose();
            foreach (var waiting in _pending.Values)
            {
                waiting.TrySetException(new IOException("gone"));
            }

            _onExit();
        }
    }

    private PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (_peer is not null)
        {
            security.AddAccessRule(new PipeAccessRule(_peer, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        }

        return security;
    }

    private void Stop()
    {
        _pipe?.Dispose();
        _pipe = null;
        if (_process is { } process)
        {
            TryKill(process);
            process.Dispose();
            _process = null;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    public void Dispose() => Stop();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out int processId);
}
