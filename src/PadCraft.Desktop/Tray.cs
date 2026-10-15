using System;
using VosPad.Localization;
namespace PadCraft.Desktop;

public sealed class Tray : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon brand;
    public Tray(Action open, Action exit)
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(L10n.Text("打开 VosPad"), null, (_, _) => open());
        menu.Items.Add(L10n.Text("退出"), null, (_, _) => exit());
        brand = new System.Drawing.Icon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "PadCraft.ico"), 32, 32);
        icon = new() { Text = "VosPad", Icon = brand, Visible = true, ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => open();
        Refresh();
    }
    public void Refresh()
    {
        if (icon.ContextMenuStrip is not { } menu) return;
        menu.Items[0].Text = L10n.Text("打开 VosPad");
        menu.Items[1].Text = L10n.Text("退出");
        menu.RightToLeft = L10n.IsRtl ? System.Windows.Forms.RightToLeft.Yes : System.Windows.Forms.RightToLeft.No;
    }
    public void Dispose() { icon.Visible = false; icon.ContextMenuStrip?.Dispose(); icon.Dispose(); brand.Dispose(); }
}
