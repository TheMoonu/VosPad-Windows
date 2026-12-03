using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VosPad.Localization;

namespace PadCraft.Core;

public sealed record TrustedDevice(Guid Id, string Name, string SecretHash, int? LastSlot, DateTimeOffset CreatedAt, DateTimeOffset SeenAt, string? UdpKey = null);
public sealed record ReceiverConfig(string Name, string Address = "127.0.0.1", int Port = 8765,
    string Backend = "diagnostic", string? BridgePath = null, bool Bluetooth = false);
public sealed record SavedData(ReceiverConfig Config, Preferences Preferences, List<TrustedDevice> Devices, List<PadLayout> Layouts);

public sealed class Store
{
    public string DirectoryPath { get; }
    private readonly string path;
    private readonly SemaphoreSlim gate = new(1, 1);
    public SavedData Data { get; private set; }
    public Store(string? directory = null)
    {
        var overrideDir = Environment.GetEnvironmentVariable("PADCRAFT_DATA_DIR");
        DirectoryPath = directory ?? (string.IsNullOrWhiteSpace(overrideDir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PadCraft") : Path.GetFullPath(overrideDir));
        Directory.CreateDirectory(DirectoryPath);
        path = Path.Combine(DirectoryPath, "settings.bin");
        Data = File.Exists(path) ? JsonSerializer.Deserialize<SavedData>(Unprotect(File.ReadAllBytes(path)), Protocol.Json)
            ?? throw new InvalidDataException(L10n.Text("配置无法读取，请恢复备份。"))
            : new(new(Environment.MachineName), new(), [], []);
        Data.Preferences.Validate();
        foreach (var layout in Data.Layouts) layout.Validate();
    }
    public static byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    public static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    public static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    public async Task Save(Func<SavedData, SavedData> update)
    {
        await gate.WaitAsync();
        try
        {
            var next = update(Data);
            var bytes = Protect(JsonSerializer.SerializeToUtf8Bytes(next, Protocol.Json));
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, overwrite: true);
            Data = next;
        }
        finally { gate.Release(); }
    }
}
