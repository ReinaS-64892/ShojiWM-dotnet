using System.Text.Json;

namespace ShojiWM;

public interface IIpcClient
{
    void Send(string name, JsonElement? payload = null);
}

public interface IIpcServer : IDisposable
{
    string SocketPath { get; }
    int ClientCount { get; }
    void Handle(string method, Func<JsonElement?, IIpcClient, JsonElement?> handler);
    void HandleAsync(string method, Func<JsonElement?, IIpcClient, CancellationToken, ValueTask<JsonElement?>> handler);
    void Broadcast(string name, JsonElement? payload = null);
    void Close();
}
