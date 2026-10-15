using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Win32;
using HIDMaestro;
using HIDMaestro.Internal;
using VosPad.Localization;

namespace PadCraft.DriverSetup;

public static class Setup
{
    private const string SdkHash = "36caefc2f457a7c69eca10e44d9e9750a3991f256eafea6000dca0e450e0635c";
    public static bool IsAdmin
    {
        get { using var identity = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); }
    }

    public static void Verify(string directory)
    { using var file = OpenSdk(directory); }

    private static FileStream OpenSdk(string directory)
    {
        var path = Path.Combine(directory, "HIDMaestro.Core.dll");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(L10n.Text("SDK 文件不能使用链接。"));
        var file = File.OpenRead(path);
        try
        {
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(file)), SdkHash, StringComparison.Ordinal))
                throw new InvalidDataException(L10n.Text("驱动 SDK 校验失败，请重新安装 VosPad。"));
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static void Install(bool consent)
    {
        if (!consent) throw new UnauthorizedAccessException(L10n.Text("请先确认驱动安装及证书信任变更。"));
        if (!IsAdmin) throw new UnauthorizedAccessException(L10n.Text("驱动安装需要管理员权限。"));
        SecurePath();
        using var sdk = OpenSdk(AppContext.BaseDirectory); // deny SDK writes/deletion until installation completes
        EnsureIdle();
        using (var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = registry.CreateSubKey(@"SOFTWARE\PadCraft\Driver"))
            key.SetValue("RollbackCleanup", HasPackages() ? 0 : 1, RegistryValueKind.DWord);
        InStage(InstallSdk);
    }

    public static void Uninstall()
    {
        if (!IsAdmin) throw new UnauthorizedAccessException(L10n.Text("驱动卸载需要管理员权限。"));
        SecurePath();
        using var sdk = OpenSdk(AppContext.BaseDirectory);
        EnsureIdle();
        InStage(RemoveSdk);
        if (HasPackages()) throw new IOException(L10n.Text("手柄驱动仍被系统占用，请重新启动 Windows 后重试卸载。"));
        RemoveCerts();
        using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        registry.DeleteSubKeyTree(@"SOFTWARE\PadCraft\Driver", throwOnMissingSubKey: false);
        using var driverKey = registry.OpenSubKey(@"SOFTWARE\HIDMaestro");
        if (driverKey is not null) throw new IOException(L10n.Text("驱动注册信息未清理完成，请重试卸载。"));
        Details.Clear();
    }

    public static void Rollback()
    {
        if (!IsAdmin) throw new UnauthorizedAccessException(L10n.Text("驱动回滚需要管理员权限。"));
        bool cleanup;
        using (var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = registry.OpenSubKey(@"SOFTWARE\PadCraft\Driver"))
            cleanup = key?.GetValue("RollbackCleanup") is int value && value == 1;
        if (cleanup) Uninstall();
    }

    public static void Commit()
    {
        if (!IsAdmin) throw new UnauthorizedAccessException(L10n.Text("驱动安装需要管理员权限。"));
        using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = registry.OpenSubKey(@"SOFTWARE\PadCraft\Driver", writable: true);
        key?.SetValue("RollbackCleanup", 0, RegistryValueKind.DWord);
    }

    private static void EnsureIdle()
    {
        foreach (var name in new[] { "PadCraft.Receiver", "PadCraft.DriverBridge", "HIDMaestroTest", "PadForge" })
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Length > 0) throw new InvalidOperationException(L10n.Text("请先完全退出 {0}，然后重试。关闭 VosPad 窗口后还需要从托盘退出。", name.StartsWith("PadCraft.", StringComparison.Ordinal) ? "VosPad" : name)); }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    private static void SecurePath()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PadCraftSupport");
        if (!string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException(L10n.Text("请使用已安装的 VosPad 驱动维护程序。"));
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException(L10n.Text("驱动维护目录不能使用链接或联接。"));
    }

    private static void InStage(Action action)
    {
        var parent = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var stage = Path.Combine(parent, "PadCraft-DriverStage-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(stage).Create(security);
        try
        {
            // The pinned SDK caches extracted executables by size. Give it a new,
            // administrator-only staging directory before any SDK method runs.
            // GetTempPath2 uses SystemTemp for SYSTEM, including deferred MSI actions.
            using var scope = new TempScope(stage);
            action();
        }
        finally
        {
            var full = Path.GetFullPath(stage);
            if (!full.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).StartsWith("PadCraft-DriverStage-", StringComparison.Ordinal)
                || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException(L10n.Text("临时驱动目录检查失败。"));
            try { Directory.Delete(full, recursive: true); }
            catch (IOException) { /* Retained files stay protected by the administrator-only ACL. */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallSdk()
    {
        // Public entry point from the pinned SDK. It skips identical installed
        // payloads and installs only its UMDF/XUSB packages; no controllers/USB transport.
        if (!DriverBuilder.FullDeploy() || !DriverBuilder.IsDriverInstalled())
            throw new InvalidOperationException(L10n.Text("驱动未完成安装，请检查系统错误后重试。"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveSdk() => HMContext.RemoveAllVirtualControllers(preserveInstall: false);

    private static bool HasPackages()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
        return Directory.EnumerateDirectories(directory, "hidmaestro.inf_*").Any()
            || Directory.EnumerateDirectories(directory, "hidmaestro_xusb.inf_*").Any();
    }

    public static bool DriverCert(X509Certificate2 cert) => cert.Subject == "CN=HIDMaestroTestCert"
        && cert.Issuer == cert.Subject
        && cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension => extension.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.3"));

    private static void RemoveCerts()
    {
        foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher, StoreName.My })
        {
            using var store = new X509Store(name, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            foreach (var cert in store.Certificates)
            {
                using (cert)
                {
                    if (!DriverCert(cert)) continue;
                    if (name == StoreName.My && cert.HasPrivateKey)
                    {
                        using var rsa = cert.GetRSAPrivateKey();
                        if (rsa is RSACng cng) cng.Key.Delete();
                        else if (rsa is RSACryptoServiceProvider csp) { csp.PersistKeyInCsp = false; csp.Clear(); }
                        else throw new CryptographicException(L10n.Text("无法清理驱动签名私钥，请重试卸载。"));
                    }
                    store.Remove(cert);
                }
            }
            foreach (var cert in store.Certificates)
                using (cert) { if (DriverCert(cert)) throw new CryptographicException(L10n.Text("驱动签名证书未清理完成，请重试卸载。")); }
        }
    }
}
