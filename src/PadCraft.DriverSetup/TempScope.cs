using System;
using System.IO;
using VosPad.Localization;

namespace PadCraft.DriverSetup;

public sealed class TempScope : IDisposable
{
    private readonly string?[] prior;
    private bool disposed;
    private static readonly string[] Names = { "TEMP", "TMP", "SystemTemp" };

    public TempScope(string directory)
    {
        prior = Array.ConvertAll(Names, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in Names) Environment.SetEnvironmentVariable(name, directory);
            if (!string.Equals(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new IOException(L10n.Text("无法建立隔离的驱动安装临时目录。"));
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (var index = 0; index < Names.Length; index++) Environment.SetEnvironmentVariable(Names[index], prior[index]);
    }
}
