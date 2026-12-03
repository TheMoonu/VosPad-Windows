using System;
using System.Diagnostics;
using VosPad.Localization;

namespace PadCraft.DriverSetup;

internal static class DriverUse
{
    internal static void EnsureIdle()
    {
        foreach (var name in new[] { "PadCraft.Receiver", "PadCraft.DriverBridge", "HIDMaestroTest", "PadForge" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length != 0)
                    throw new InvalidOperationException(L10n.Text("请先完全退出 {0}，然后重试。关闭 VosPad 窗口后还需要从托盘退出。", name.StartsWith("PadCraft.", StringComparison.Ordinal) ? "VosPad" : name));
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
    }
}
