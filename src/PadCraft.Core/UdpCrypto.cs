using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PadCraft.Core;

// All header bytes are authenticated. Handshake and session keys are separated
// by HKDF context and direction; session nonces never wrap or repeat.
internal static class UdpCrypto
{
    internal const int Header = 33;
    internal static byte[] Key(byte[] root, byte[] salt, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 32, salt, Encoding.UTF8.GetBytes("vospad-udp-v1/" + purpose));
    internal static byte[] Seal(byte kind, Guid id, byte[] nonce, byte[] key, byte[] plain)
    {
        if (nonce.Length != 12 || plain.Length > 1100) throw new InvalidDataException("UDP size");
        var data = new byte[Header + plain.Length + 16];
        "VPU1"u8.CopyTo(data); data[4] = kind;
        id.TryWriteBytes(data.AsSpan(5, 16), bigEndian: true, out _);
        nonce.CopyTo(data, 21);
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(nonce, plain, data.AsSpan(Header, plain.Length), data.AsSpan(Header + plain.Length, 16), data.AsSpan(0, Header));
        return data;
    }
    internal static byte[] Open(byte[] data, byte[] key)
    {
        if (!Valid(data)) throw new InvalidDataException("UDP header");
        var plain = new byte[data.Length - Header - 16];
        using var cipher = new AesGcm(key, 16);
        cipher.Decrypt(data.AsSpan(21, 12), data.AsSpan(Header, plain.Length), data.AsSpan(Header + plain.Length, 16), plain, data.AsSpan(0, Header));
        return plain;
    }
    internal static bool Valid(byte[] data) => data.Length is >= Header + 16 and <= 1200 && data.AsSpan(0, 4).SequenceEqual("VPU1"u8);
    internal static Guid Id(byte[] data) => new(data.AsSpan(5, 16), bigEndian: true);
    internal static byte[] Nonce(uint sequence)
    {
        var nonce = new byte[12]; BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8), sequence); return nonce;
    }
    internal static uint Sequence(byte[] data)
    {
        if (!data.AsSpan(21, 8).SequenceEqual(new byte[8])) throw new InvalidDataException("UDP nonce");
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(29, 4));
    }
}
