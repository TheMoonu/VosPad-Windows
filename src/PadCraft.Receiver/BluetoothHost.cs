using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using PadCraft.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;
using VosPad.Localization;

namespace PadCraft.ReceiverApp;

internal sealed class BluetoothHost(Guid serviceId, Func<Action, bool> dispatch,
    Func<BluetoothWrite, IBluetoothPeer> open) : IBluetoothHost
{
    private static readonly Guid Uplink = new("6ca7b201-87ee-4ca9-a20a-f8a603b2ae11");
    private static readonly Guid Downlink = new("6ca7b202-87ee-4ca9-a20a-f8a603b2ae11");
    private readonly BluetoothLEAdvertisementWatcher watcher = new() { ScanningMode = BluetoothLEScanningMode.Active };
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<ulong, TaskCompletionSource> links = [];
    private readonly HashSet<IBluetoothPeer> peers = [];
    private readonly RateLimit attempts = new(1, TimeSpan.FromSeconds(2));
    private readonly object gate = new();
    private volatile string? error;
    public BluetoothOffer? Offer => watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started ? new(1, serviceId.ToString("D")) : null;
    public string Status
    {
        get
        {
            int playing;
            lock (gate) playing = peers.Count(p => p.HasPlayer);
            return playing > 0 ? L10n.Text("{0} / 4 已连接", playing) : error ?? L10n.Text("正在搜索 iPhone");
        }
    }

    public async Task Start()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        if (adapter is null || !adapter.IsCentralRoleSupported || !adapter.IsLowEnergySupported)
            throw new InvalidOperationException(L10n.Text("蓝牙不可用"));
        watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(serviceId);
        watcher.Received += Found;
        watcher.Stopped += Stopped;
        watcher.Start();
    }

    private void Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (!stop.IsCancellationRequested) error = L10n.Text("蓝牙不可用") + " · " + args.Error;
    }

    private void Found(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        var address = args.BluetoothAddress;
        var type = args.BluetoothAddressType;
        TaskCompletionSource done;
        lock (gate)
        {
            if (stop.IsCancellationRequested || links.Count >= 4 || links.ContainsKey(address) || !attempts.Allow(address.ToString())) return;
            done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            links.Add(address, done);
        }
        // Device access may require OS consent. Initiate it on the window's dispatcher.
        if (!dispatch(() => _ = Connect(address, type, done))) Complete(address, done);
    }

    private void Complete(ulong address, TaskCompletionSource done)
    {
        lock (gate) { links.Remove(address); done.TrySetResult(); }
    }

    private async Task Connect(ulong address, BluetoothAddressType type, TaskCompletionSource done)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var waiting = true;
        try
        {
            life.CancelAfter(TimeSpan.FromSeconds(15));
            using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address, type).AsTask(life.Token)
                ?? throw new IOException("Bluetooth device unavailable");
            var result = await device.GetGattServicesForUuidAsync(serviceId, BluetoothCacheMode.Uncached).AsTask(life.Token);
            if (result.Status != GattCommunicationStatus.Success || result.Services.Count != 1)
            {
                foreach (var item in result.Services) item.Dispose();
                throw new IOException("GATT service: " + result.Status);
            }
            using var service = result.Services[0];
            using var session = service.Session;
            var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(life.Token);
            var up = chars.Characteristics.FirstOrDefault(c => c.Uuid == Uplink && c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify));
            var down = chars.Characteristics.FirstOrDefault(c => c.Uuid == Downlink && c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write));
            if (chars.Status != GattCommunicationStatus.Success || up is null || down is null)
                throw new IOException("GATT characteristics: " + chars.Status);
            var fragments = new BleFragments();
            var outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8) { SingleReader = true });
            await using var protocol = open((data, rumble, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (rumble && outbox.Reader.Count > 0) return Task.CompletedTask;
                if (!outbox.Writer.TryWrite(data))
                {
                    life.Cancel();
                    throw new OperationCanceledException("Bluetooth output congested");
                }
                return Task.CompletedTask;
            });
            void Changed(GattCharacteristic _, GattValueChangedEventArgs args)
            {
                if (args.CharacteristicValue.Length is < 2 or > 512 || life.IsCancellationRequested) return;
                using var reader = DataReader.FromBuffer(args.CharacteristicValue);
                byte[] fragment = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(fragment);
                lock (fragments)
                {
                    if (!life.IsCancellationRequested && fragments.Add(fragment) is { } packet) protocol.Submit(packet);
                }
            }
            void Disconnected(BluetoothLEDevice sender, object _)
            {
                if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                {
                    try { life.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
            up.ValueChanged += Changed;
            device.ConnectionStatusChanged += Disconnected;
            try
            {
                var subscribed = await up.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(life.Token);
                if (subscribed != GattCommunicationStatus.Success) throw new IOException("GATT subscribe: " + subscribed);
                life.CancelAfter(Timeout.InfiniteTimeSpan);
                waiting = false;
                error = null;
                lock (gate) peers.Add(protocol);
                var writer = Write(outbox.Reader, down, session, life);
                try
                {
                    var idle = Stopwatch.GetTimestamp();
                    while (!life.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), life.Token);
                        if (protocol.HasPlayer) idle = Stopwatch.GetTimestamp();
                        else if (Stopwatch.GetElapsedTime(idle) > TimeSpan.FromSeconds(20)) break;
                    }
                }
                catch (OperationCanceledException) when (life.IsCancellationRequested) { }
                finally
                {
                    life.Cancel(); outbox.Writer.TryComplete();
                    await protocol.DisposeAsync();
                    await writer;
                }
            }
            finally
            {
                device.ConnectionStatusChanged -= Disconnected;
                up.ValueChanged -= Changed;
                life.Cancel();
                lock (gate) peers.Remove(protocol);
                outbox.Writer.TryComplete();
                if (!waiting && device.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    using var timeout = new CancellationTokenSource(500);
                    try { await up.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(timeout.Token); }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Runtime.InteropServices.COMException) { }
                }
            }
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested)
        {
            if (waiting && !stop.IsCancellationRequested) error = L10n.Text("蓝牙连接失败");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!stop.IsCancellationRequested) error = L10n.Text("蓝牙连接失败") + " · " + ex.Message;
        }
        finally { Complete(address, done); }
    }

    private static async Task Write(ChannelReader<byte[]> output, GattCharacteristic target, GattSession session, CancellationTokenSource life)
    {
        try
        {
            await foreach (var packet in output.ReadAllAsync(life.Token).ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                int capacity = Math.Clamp((int)session.MaxPduSize - 3, 20, 512);
                foreach (var fragment in BleFragments.Split(packet, capacity))
                {
                    using var writer = new DataWriter();
                    writer.WriteBytes(fragment);
                    var result = await target.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithResponse).AsTask(timeout.Token).ConfigureAwait(false);
                    if (result != GattCommunicationStatus.Success) throw new IOException("GATT write: " + result);
                }
            }
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested) { }
        catch (OperationCanceledException ex) { throw new IOException("GATT write timed out", ex); }
        finally { await life.CancelAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        watcher.Received -= Found;
        watcher.Stopped -= Stopped;
        if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
        Task[] tasks;
        lock (gate) tasks = links.Values.Select(t => t.Task).ToArray();
        await Task.WhenAll(tasks);
        stop.Dispose();
    }
}

internal sealed class BleFragments
{
    private const int Limit = 1200;
    private readonly byte[] buffer = new byte[Limit];
    private int length, next = -1;
    internal byte[]? Add(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length < 2) { next = -1; return null; }
        var index = chunk[0] & 63;
        if ((chunk[0] & 128) != 0) { next = 0; length = 0; }
        if (index != next || length + chunk.Length - 1 > Limit) { next = -1; return null; }
        chunk[1..].CopyTo(buffer.AsSpan(length));
        length += chunk.Length - 1;
        if ((chunk[0] & 64) != 0) { next = -1; return buffer[..length]; }
        next = index == 63 ? -1 : index + 1;
        return null;
    }
    internal static IEnumerable<byte[]> Split(byte[] data, int capacity)
    {
        if (data.Length is < 1 or > Limit || capacity is < 20 or > 512) throw new InvalidDataException("Bluetooth packet size");
        int offset = 0;
        for (var index = 0; offset < data.Length; index++)
        {
            var count = Math.Min(capacity - 1, data.Length - offset);
            var chunk = new byte[count + 1];
            chunk[0] = (byte)(index | (offset == 0 ? 128 : 0) | (offset + count == data.Length ? 64 : 0));
            Array.Copy(data, offset, chunk, 1, count);
            offset += count;
            yield return chunk;
        }
    }
}
