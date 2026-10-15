using System;
using System.Windows.Forms;
using VosPad.Localization;

namespace PadCraft.Desktop;

public static class Dialogs
{
    private sealed record Owner(IntPtr Handle) : IWin32Window;
    public static string? Open(IntPtr owner)
    {
        using var picker = new OpenFileDialog { Filter = L10n.Text("JSON 布局 (*.json)|*.json"), Title = L10n.Text("导入 VosPad 布局"), CheckFileExists = true };
        return picker.ShowDialog(new Owner(owner)) == DialogResult.OK ? picker.FileName : null;
    }
    public static string? Save(IntPtr owner, string name)
    {
        using var picker = new SaveFileDialog { FileName = name + ".json", Filter = "JSON (*.json)|*.json", Title = L10n.Text("导出 VosPad JSON"), AddExtension = true, DefaultExt = "json" };
        return picker.ShowDialog(new Owner(owner)) == DialogResult.OK ? picker.FileName : null;
    }
}
