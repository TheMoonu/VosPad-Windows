using System;
using System.IO;
using System.Text.Json;

namespace PadCraft.DriverSetup;

internal static class Details
{
    public static void Clear()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PadCraftSupport");
        foreach (var name in new[] { "install-error.json", "uninstall-error.json" })
            File.Delete(Path.Combine(root, name));
    }

    public static void Save(string operation, Exception error)
    {
        if (!Setup.IsAdmin || operation is not ("--install" or "--uninstall")) return;
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PadCraftSupport");
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
        var name = operation == "--install" ? "install-error.json" : "uninstall-error.json";
        var path = Path.Combine(directory, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
        File.WriteAllText(path, JsonSerializer.Serialize(new { At = DateTimeOffset.UtcNow, Message = error.Message, Details = error.ToString() }));
    }
}
