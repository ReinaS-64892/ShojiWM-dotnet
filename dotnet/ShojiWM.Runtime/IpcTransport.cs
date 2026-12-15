using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace ShojiWM.Runtime;

// Workers own only bytes, sockets and queues. Configuration delegates and
// collectible types never enter the networking tasks.
internal sealed class IpcTransport
{
    private const int MaxFrame = 1024 * 1024;
    private const int MaxClients = 64;
    private readonly Socket listener;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<Client, Task> clients = new();
    private readonly Channel<(Client Client, byte[] Line)> incoming =
        Channel.CreateBounded<(Client, byte[])>(128);
    private readonly Task accepting;
    internal int Count => clients.Count;

    internal static Socket Bind(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try {
            // Never unlink an existing file or another runtime's listener.
            socket.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(MaxClients);
            return socket;
        } catch { socket.Dispose(); throw; }
    }

    internal IpcTransport(Socket socket)
    {
        listener = socket;
        using (ExecutionContext.SuppressFlow()) accepting = Task.Run(Accept);
    }

    internal bool TryRead(out (Client Client, byte[] Line) request) => incoming.Reader.TryRead(out request);

    internal void Broadcast(string name, JsonElement? payload)
    {
        var frame = Frame(new { @event = name, payload });
        foreach (var client in clients.Keys) client.Enqueue(frame);
    }

    private static byte[] Frame<T>(T message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length > MaxFrame) throw new ArgumentException("IPC frame exceeds 1 MiB");
        Array.Resize(ref bytes, bytes.Length + 1);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    internal sealed class Client(Socket socket) : IIpcClient
    {
        private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(64);
        private int queuedBytes;
        internal void Enqueue(byte[] frame)
        {
            if (Interlocked.Add(ref queuedBytes, frame.Length) > 4 * MaxFrame || !outgoing.Writer.TryWrite(frame)) {
                Interlocked.Add(ref queuedBytes, -frame.Length);
                socket.Dispose();
            }
        }
        public void Send(string name, JsonElement? payload = null) => Enqueue(Frame(new { @event = name, payload }));
        internal void Reply(JsonElement id, JsonElement? result) => Enqueue(Frame(new { id, result }));
        internal void Error(JsonElement id, string error) => Enqueue(Frame(new { id, error }));

        private async Task Write(NetworkStream stream, CancellationToken token)
        {
            await foreach (var bytes in outgoing.Reader.ReadAllAsync(token)) {
                await stream.WriteAsync(bytes, token);
                Interlocked.Add(ref queuedBytes, -bytes.Length);
            }
        }

        private async Task Read(NetworkStream stream, IpcTransport owner, CancellationToken token)
        {
            var buffer = new byte[8192];
            using var line = new MemoryStream();
            while (true) {
                var count = await stream.ReadAsync(buffer, token);
                if (count == 0) return;
                for (var start = 0; start < count;) {
                    var newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                    var end = newline < 0 ? count : newline;
                    if (line.Length + end - start > MaxFrame) return;
                    line.Write(buffer, start, end - start);
                    start = end + 1;
                    if (newline < 0 || line.Length == 0) continue;
                    await owner.incoming.Writer.WriteAsync((this, line.ToArray()), token);
                    line.SetLength(0);
                    NativeEntryPoint.WakeRuntime();
                }
            }
        }

        internal async Task Serve(IpcTransport owner)
        {
            using (socket)
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(owner.stop.Token))
            using (var stream = new NetworkStream(socket)) {
                var read = Read(stream, owner, cancel.Token);
                var write = Write(stream, cancel.Token);
                await Task.WhenAny(read, write);
                outgoing.Writer.TryComplete();
                cancel.Cancel();
                try { await Task.WhenAll(read, write); }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private async Task Accept()
    {
        try {
            while (!stop.IsCancellationRequested) {
                var socket = await listener.AcceptAsync(stop.Token);
                if (clients.Count >= MaxClients) { socket.Dispose(); continue; }
                var client = new Client(socket);
                var task = client.Serve(this);
                clients[client] = task;
                _ = task.ContinueWith(completed => {
                    clients.TryRemove(client, out _);
                    if (completed.Exception is { } error) Console.Error.WriteLine($"IPC client failed {error}");
                }, TaskScheduler.Default);
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException e) { Console.Error.WriteLine($"IPC accept failed {e}"); }
    }

    internal Socket Stop()
    {
        stop.Cancel();
        accepting.GetAwaiter().GetResult();
        Task.WhenAll(clients.Values).GetAwaiter().GetResult();
        stop.Dispose();
        return listener;
    }
}
