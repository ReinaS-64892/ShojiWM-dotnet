using System.Net.Sockets;
using System.Text.Json;

namespace ShojiWM.Runtime;

// Async continuations re-enter through scheduler ticks. Never wait for a
// handler on the compositor thread, even if it awaits a second IPC request.
internal sealed class IpcServer(string path) : SynchronizationContext, IIpcServer
{
    private readonly int owner = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, Func<JsonElement?, IIpcClient, CancellationToken, ValueTask<JsonElement?>>> handlers = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> continuations = new();
    private readonly CancellationTokenSource lifetime = new();
    private IpcTransport? transport;
    private bool closed;
    private int activeRequests;
    public string SocketPath => path;
    public int ClientCount => transport?.Count ?? 0;

    private void CheckOwner()
    {
        if (owner != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("IPC server belongs to the configuration thread");
    }

    public void Handle(string method, Func<JsonElement?, IIpcClient, JsonElement?> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        HandleAsync(method, (args, client, _) => ValueTask.FromResult(handler(args, client)));
    }
    public void HandleAsync(string method, Func<JsonElement?, IIpcClient, CancellationToken, ValueTask<JsonElement?>> handler)
    {
        CheckOwner();
        ObjectDisposedException.ThrowIf(closed, this);
        ArgumentNullException.ThrowIfNull(handler);
        handlers[method] = handler;
    }
    public void Broadcast(string name, JsonElement? payload = null)
    {
        CheckOwner();
        transport?.Broadcast(name, payload);
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        lock (continuations) {
            if (closed) return;
            continuations.Enqueue((callback, state));
            NativeEntryPoint.WakeRuntime();
        }
    }

    private bool Dispatch(IpcTransport.Client client, byte[] line)
    {
        JsonElement request;
        try { request = JsonElement.Parse(line); }
        catch (JsonException) { return false; }
        if (request.ValueKind != JsonValueKind.Object) return false;
        var reply = request.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
        string? name;
        try {
            name = request.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String
                ? method.GetString() : null;
        } catch (InvalidOperationException) { return false; }
        if (name is null || !handlers.TryGetValue(name, out var handler)) {
            if (reply) client.Error(id, $"unknown method: {name?[..Math.Min(4096, name.Length)]}");
            return false;
        }
        if (activeRequests >= 128) {
            if (reply) client.Error(id, "too many pending IPC requests");
            return false;
        }
        _ = Invoke();
        return true;

        async Task Invoke()
        {
            activeRequests++;
            try {
                var result = await handler(request.TryGetProperty("params", out var args) ? args : null, client, lifetime.Token);
                if (reply && !closed) client.Reply(id, result);
            } catch (Exception e) {
                if (reply && !closed) client.Error(id, e.Message[..Math.Min(4096, e.Message.Length)]);
            } finally { activeRequests--; }
        }
    }

    internal bool Drain()
    {
        if (transport is null) return false;
        var previous = Current;
        SetSynchronizationContext(this);
        var invoked = false;
        try {
            for (var i = 0; i < 64 && transport is not null; i++) {
                var received = transport.TryRead(out var request);
                if (received) invoked |= Dispatch(request.Client, request.Line);
                (SendOrPostCallback Callback, object? State) work;
                lock (continuations) {
                    if (!continuations.TryDequeue(out work)) {
                        if (!received) return invoked;
                        continue;
                    }
                }
                work.Callback(work.State);
                invoked = true;
            }
            if (transport is not null) NativeEntryPoint.WakeRuntime();
            return invoked;
        } finally { SetSynchronizationContext(previous); }
    }

    internal static void Activate(List<IpcServer> servers, List<IpcServer>? previous)
    {
        // Bind every new path before disturbing an existing generation.
        var sockets = new Dictionary<string, Socket>();
        var reuse = previous?.Where(s => s.transport is not null).ToDictionary(s => s.SocketPath) ?? [];
        try {
            foreach (var server in servers)
                if (!server.closed && !reuse.ContainsKey(server.SocketPath))
                    sockets[server.SocketPath] = IpcTransport.Bind(server.SocketPath);
            foreach (var server in servers) {
                if (server.closed) continue;
                if (reuse.TryGetValue(server.SocketPath, out var old)) {
                    var listener = old.transport!.Stop();
                    old.transport = null;
                    server.transport = new(listener);
                } else {
                    server.transport = new(sockets[server.SocketPath]);
                    sockets.Remove(server.SocketPath);
                }
            }
        } finally {
            foreach (var socket in sockets.Values) socket.Dispose();
        }
    }

    public void Dispose() => Close();
    public void Close()
    {
        CheckOwner();
        lock (continuations) {
            if (closed) return;
            closed = true;
            continuations.Clear();
        }
        handlers.Clear();
        transport?.Stop().Dispose();
        transport = null;
        try { lifetime.Cancel(); }
        catch (AggregateException error) { Console.Error.WriteLine($"IPC cancellation failed {error}"); }
        finally { lifetime.Dispose(); }
    }
}
