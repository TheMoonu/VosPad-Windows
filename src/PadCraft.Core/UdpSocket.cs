using System.Net.WebSockets;
using System.Net.Sockets;
using System.Text.Json;

namespace PadCraft.Core;

// Adapts the existing authenticated player/feedback lifecycle to encrypted UDP.
// No WebSocket traffic is sent, and no plaintext listener is introduced.
internal sealed class UdpSocket(Func<byte[], CancellationToken, Task> send, bool bluetooth = false) : WebSocket
{
    internal bool IsBluetooth { get; } = bluetooth;
    internal string Transport => IsBluetooth ? "Bluetooth LE" : "AES-GCM UDP";
    private int closed;
    public override WebSocketCloseStatus? CloseStatus => Volatile.Read(ref closed) == 0 ? null : WebSocketCloseStatus.NormalClosure;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override WebSocketState State => Volatile.Read(ref closed) == 0 ? WebSocketState.Open : WebSocketState.Closed;
    public override void Abort() => Interlocked.Exchange(ref closed, 1);
    public override void Dispose() => Abort();
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken token) => CloseOutputAsync(closeStatus, description, token);
    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? description, CancellationToken token)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        await Write(JsonSerializer.SerializeToUtf8Bytes(new { type = "closed", code = (int)closeStatus }, Protocol.Json), token);
    }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token) =>
        Task.FromException<WebSocketReceiveResult>(new NotSupportedException("UDP is received by UdpHost"));
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken token)
    {
        if (State != WebSocketState.Open || messageType != WebSocketMessageType.Text || !endOfMessage || buffer.Count > 1100)
            throw new InvalidOperationException("UDP output unavailable");
        return Write(buffer.ToArray(), token);
    }
    private async Task Write(byte[] data, CancellationToken token)
    {
        try { await send(data, token); }
        catch (SocketException error) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, error); }
    }
}
