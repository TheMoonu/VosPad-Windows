using Microsoft.Win32;

namespace PadCraft.Core;

public static class Startup
{
    public static bool Game(IEnumerable<string> args, bool installed, string? backend)
    {
        if (args.Contains("--diagnostic")) return false;
        if (args.Contains("--driver")) return true;
        return installed || backend == "hidmaestro";
    }

    public static bool DriverReady()
    {
        try
        {
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = registry.OpenSubKey(@"SOFTWARE\HIDMaestro");
            if (key?.GetValue("InstalledManifestSha256") is not string { Length: 64 }) return false;
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
            return Directory.EnumerateDirectories(directory, "hidmaestro.inf_*").Any()
                && Directory.EnumerateDirectories(directory, "hidmaestro_xusb.inf_*").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
}
