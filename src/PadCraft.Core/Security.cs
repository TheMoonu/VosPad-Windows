using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PadCraft.Core;

public sealed class Pairing
{
    private string? token;
    private long created;
    public bool Active => token is not null && Stopwatch.GetElapsedTime(created).TotalSeconds < 120;
    internal string? Current => Active ? token : null;
    public string Issue()
    {
        token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        created = Stopwatch.GetTimestamp();
        return token;
    }
    public bool Consume(string supplied)
    {
        if (token is null || Stopwatch.GetElapsedTime(created).TotalSeconds >= 120 || !Store.Same(token, supplied)) return false;
        token = null;
        return true;
    }
}

public sealed class RateLimit(int limit, TimeSpan window)
{
    private readonly Dictionary<string, (long Start, int Count)> entries = [];
    private readonly object gate = new();
    public bool Allow(string key)
    {
        lock (gate)
        {
            if (entries.Count >= 2048)
                foreach (var old in entries.Where(e => Stopwatch.GetElapsedTime(e.Value.Start) >= window).Select(e => e.Key).ToArray()) entries.Remove(old);
            if (!entries.TryGetValue(key, out var v) || Stopwatch.GetElapsedTime(v.Start) >= window)
                v = (Stopwatch.GetTimestamp(), 0);
            if (entries.Count >= 2048 && !entries.ContainsKey(key)) return false;
            entries[key] = (v.Start, v.Count + 1);
            if (entries.Count > 1024)
                foreach (var old in entries.Where(e => Stopwatch.GetElapsedTime(e.Value.Start) >= window).Select(e => e.Key).ToArray()) entries.Remove(old);
            return v.Count < limit;
        }
    }
}

public static class Tls
{
    public static X509Certificate2 Load(Store store)
    {
        var path = Path.Combine(store.DirectoryPath, "identity.bin");
        if (File.Exists(path))
        {
            var existing = X509CertificateLoader.LoadPkcs12(Store.Unprotect(File.ReadAllBytes(path)), null, X509KeyStorageFlags.UserKeySet);
            if (existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(1)) return existing;
            existing.Dispose();
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=PadCraft Receiver", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        if (IPAddress.TryParse(store.Data.Config.Address, out var ip)) names.AddIpAddress(ip);
        req.CertificateExtensions.Add(names.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        var bytes = cert.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, Store.Protect(bytes));
        // Schannel needs a user key container. Dispose removes this temporary key;
        // the long-term PFX remains DPAPI protected without installing a trusted certificate.
        return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
    }
    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexStringLower(SHA256.HashData(cert.RawData));
    public static bool IsLocal(IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return IPAddress.IsLoopback(address) || b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31;
    }
}
