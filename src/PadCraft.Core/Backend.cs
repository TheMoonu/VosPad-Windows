using System.Diagnostics;
using System.Text.Json;
using PadCraft.Contracts;
using VosPad.Localization;

namespace PadCraft.Core;

public interface IRumbleBackend
{
    event Action<Rumble>? Rumbled;
}

public interface IVirtualControllerBackend : IAsyncDisposable
{
    string Name { get; }
    bool Ready { get; }
    string? Error { get; }
    Task Start();
    Task Create(int slot);
    Task Update(int slot, PadState state);
    Task Remove(int slot);
}

public sealed class DiagnosticBackend : IVirtualControllerBackend
{
    public string Name => L10n.Text("诊断模式");
    public bool Ready => false;
    public string? Error => L10n.Text("尚未接入虚拟 Xbox 手柄；当前输入只用于检测。");
    public Task Start() => Task.CompletedTask;
    public Task Create(int slot) => Task.CompletedTask;
    public Task Update(int slot, PadState state) => Task.CompletedTask;
    public Task Remove(int slot) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class BridgeBackend(string path) : IVirtualControllerBackend, IRumbleBackend
{
    public event Action<Rumble>? Rumbled;
    public string Name => "HIDMaestro";
    public bool Ready { get; private set; }
    public string? Error { get; private set; }
    private Process? process;
    private int id;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object replies = new();
    private readonly CancellationTokenSource stop = new();
    private Task? reader;
    private TaskCompletionSource<bool>? pending;
    private int requestId;
    private volatile bool disposing;
    public async Task Start()
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) || !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L10n.Text("驱动桥路径无效。"));
        process = Process.Start(new ProcessStartInfo(full)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(full),
        }) ?? throw new IOException(L10n.Text("无法启动驱动桥。"));
        reader = Read(process, stop.Token);
        await Command("status", 0, null, 5000);
        for (var slot = 1; slot <= 4; slot++) await Command("create", slot, null, 15000);
        Ready = true;
    }
    private async Task Command(string op, int slot, PadState? state, int timeout = 250)
    {
        await gate.WaitAsync();
        try
        {
            if (process is null || process.HasExited) throw new IOException(L10n.Text("驱动桥不可用。"));
            var request = ++id;
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (replies) { requestId = request; pending = answer; }
            using var cts = new CancellationTokenSource(timeout);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id = request, op, slot, state }, Protocol.Json).AsMemory(), cts.Token);
            await process.StandardInput.FlushAsync(cts.Token);
            if (!await answer.Task.WaitAsync(cts.Token)) throw new IOException(L10n.Text("驱动命令失败。"));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            Ready = false;
            Error = L10n.Text("驱动失去响应，输入已停止。请重启接收器。");
            if (process is { HasExited: false }) process.Kill(entireProcessTree: true);
            throw new IOException(Error, e);
        }
        finally { lock (replies) { pending = null; } gate.Release(); }
    }
    private async Task Read(Process child, CancellationToken token)
    {
        try
        {
            while (await child.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.Length > 4096) throw new InvalidDataException("Driver response too large");
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
                var root = document.RootElement;
                if (root.TryGetProperty("type", out var type) && type.GetString() == "rumble")
                {
                    var slot = root.GetProperty("slot").GetInt32();
                    var left = root.GetProperty("left").GetByte();
                    var right = root.GetProperty("right").GetByte();
                    if (slot is < 1 or > 4) throw new InvalidDataException("Invalid feedback slot");
                    Rumbled?.Invoke(new(slot, left, right));
                    continue;
                }
                lock (replies)
                {
                    if (pending is null || root.GetProperty("id").GetInt32() != requestId)
                        throw new InvalidDataException("Unexpected driver reply");
                    pending.TrySetResult(root.GetProperty("ok").GetBoolean());
                }
            }
            if (!token.IsCancellationRequested) throw new IOException("Driver bridge exited");
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ObjectDisposedException)
        {
            lock (replies) { pending?.TrySetException(new IOException("Driver output stopped", error)); }
            if (!disposing)
            {
                Ready = false; Error = L10n.Text("驱动失去响应，输入已停止。请重启接收器。");
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
        }
    }
    public Task Create(int slot) => Ready ? Task.CompletedTask : Task.FromException(new IOException(L10n.Text("驱动未就绪。")));
    public Task Update(int slot, PadState state) => Command("state", slot, state);
    public Task Remove(int slot) => Ready ? Update(slot, PadState.Neutral(slot)) : Task.CompletedTask;
    public async ValueTask DisposeAsync()
    {
        disposing = true;
        if (process is not null)
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                try { using var cts = new CancellationTokenSource(3000); await process.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { process.Kill(entireProcessTree: true); }
            }
        }
        await stop.CancelAsync();
        if (reader is not null) await reader;
        process?.Dispose();
        stop.Dispose();
        gate.Dispose();
        Ready = false;
    }
}
