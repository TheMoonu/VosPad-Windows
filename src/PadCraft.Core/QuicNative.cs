using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PadCraft.Core;

// MsQuic API v2, Windows x64 ABI. Only public, stable API entries are used.
// Layouts follow microsoft/msquic v2.4.16 src/inc/msquic.h; no runtime reflection.
internal sealed class QuicNative : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Callback(nint handle, nint context, nint evt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenApi(uint version, out nint table);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CloseApi(nint table);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Register(in Registration config, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void CloseHandle(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Configure(nint registration, in Buffer alpn, uint count, in Settings settings, uint size, nint context, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int LoadCredential(nint config, in Credential credential);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int OpenListener(nint registration, Callback callback, nint context, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StartListener(nint listener, in Buffer alpn, uint count, nint address);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SetHandler(nint handle, Callback callback, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int SetConfig(nint connection, nint config);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ShutdownHandle(nint handle, uint flags, ulong error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int SendDatagram(nint connection, nint buffers, uint count, uint flags, nint context);

    [StructLayout(LayoutKind.Sequential)] private struct Registration { public nint Name; public int Profile; }
    [StructLayout(LayoutKind.Sequential)] internal struct Buffer { public uint Length; public nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Credential
    {
        public int Type; public uint Flags; public nint Certificate; public nint Principal;
        public nint Reserved; public nint AsyncHandler; public uint Ciphers; public nint CaFile;
    }
    [StructLayout(LayoutKind.Explicit, Size = 144)] private struct Settings
    {
        [FieldOffset(0)] public ulong IsSet;
        [FieldOffset(16)] public ulong HandshakeMs;
        [FieldOffset(24)] public ulong IdleMs;
        [FieldOffset(88)] public uint KeepAliveMs;
        [FieldOffset(94)] public ushort BidiStreams;
        [FieldOffset(96)] public ushort UniStreams;
        [FieldOffset(106)] public byte Flags;
    }

    private nint library;
    private nint table;
    private nint registration;
    private nint configuration;
    private readonly CloseApi closeApi;
    private readonly CloseHandle closeRegistration;
    private readonly CloseHandle closeConfiguration;
    private readonly StartListener startListener;
    internal readonly OpenListener ListenerOpen;
    internal readonly CloseHandle ListenerClose;
    internal readonly CloseHandle ConnectionClose;
    internal readonly ShutdownHandle ConnectionShutdown;
    internal readonly SetHandler SetCallback;
    internal readonly SetConfig ConnectionSetConfig;
    internal readonly SendDatagram DatagramSend;
    internal nint RegistrationHandle => registration;
    internal nint ConfigHandle => configuration;
    internal const int Refused = unchecked((int)0x80004004); // E_ABORT

    internal QuicNative(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) throw new PlatformNotSupportedException("QUIC requires Windows x64.");
        var path = Path.Combine(AppContext.BaseDirectory, "msquic.dll");
        if (!File.Exists(path)) path = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "msquic.dll");
        // Never load a QUIC library from the working directory or PATH.
        library = NativeLibrary.Load(path);
        try
        {
            closeApi = Marshal.GetDelegateForFunctionPointer<CloseApi>(NativeLibrary.GetExport(library, "MsQuicClose"));
            var open = Marshal.GetDelegateForFunctionPointer<OpenApi>(NativeLibrary.GetExport(library, "MsQuicOpenVersion"));
            Check(open(2, out table));
            closeRegistration = Entry<CloseHandle>(6);
            closeConfiguration = Entry<CloseHandle>(9);
            ListenerOpen = Entry<OpenListener>(11); ListenerClose = Entry<CloseHandle>(12);
            startListener = Entry<StartListener>(13);
            ConnectionClose = Entry<CloseHandle>(16); ConnectionShutdown = Entry<ShutdownHandle>(17);
            SetCallback = Entry<SetHandler>(2); ConnectionSetConfig = Entry<SetConfig>(19);
            DatagramSend = Entry<SendDatagram>(28);
            var name = Marshal.StringToCoTaskMemUTF8("PadCraft");
            try { Check(Entry<Register>(5)(new Registration { Name = name, Profile = 0 }, out registration)); }
            finally { Marshal.FreeCoTaskMem(name); }
            WithAlpn(alpn =>
            {
                var settings = new Settings
                {
                    IsSet = (1UL << 1) | (1UL << 2) | (1UL << 16) | (1UL << 18) | (1UL << 19) | (1UL << 27) | (1UL << 28),
                    HandshakeMs = 3000, IdleMs = 5000, KeepAliveMs = 500,
                    BidiStreams = 0, UniStreams = 0, Flags = 8, // DatagramReceiveEnabled, no resumption/0-RTT
                };
                Check(Entry<Configure>(8)(registration, alpn, 1, settings, (uint)Marshal.SizeOf<Settings>(), 0, out configuration));
            });
            // Schannel uses the same leaf certificate as HTTPS/WSS, pinned by the iPhone.
            Check(Entry<LoadCredential>(10)(configuration, new Credential { Type = 3, Certificate = certificate.Handle }));
        }
        catch { Dispose(); throw; }
    }

    private T Entry<T>(int index) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, index * IntPtr.Size));
    internal static void Check(int status) { if (status < 0) throw new IOException($"MsQuic error 0x{status:X8}"); }
    private static void WithAlpn(Action<Buffer> action)
    {
        var bytes = Encoding.ASCII.GetBytes(QuicHost.Alpn);
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); action(new Buffer { Length = (uint)bytes.Length, Data = pointer }); }
        finally { Marshal.FreeHGlobal(pointer); }
    }
    internal void Listen(nint listener, System.Net.IPAddress address, int port)
    {
        var bytes = new byte[28]; // QUIC_ADDR / SOCKADDR_INET
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes, 2); // AF_INET
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)port);
        address.GetAddressBytes().CopyTo(bytes, 4);
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); WithAlpn(alpn => Check(startListener(listener, alpn, 1, pointer))); }
        finally { Marshal.FreeHGlobal(pointer); }
    }
    public void Dispose()
    {
        if (configuration != 0) { closeConfiguration(configuration); configuration = 0; }
        if (registration != 0) { closeRegistration(registration); registration = 0; }
        if (table != 0) { closeApi(table); table = 0; }
        if (library != 0) { NativeLibrary.Free(library); library = 0; }
        GC.KeepAlive(this);
    }
}
