using Microsoft.UI.Xaml;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using PadCraft.Core;
using VosPad.Localization;

namespace PadCraft.ReceiverApp;

public partial class App : Microsoft.UI.Xaml.Application
{
    private Window? window;
    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        L10n.Init();
        bool? gameMode;
        string? message = null;
        try
        {
            var startup = new Store();
            var backend = File.Exists(Path.Combine(startup.DirectoryPath, "settings.bin")) ? startup.Data.Config.Backend : null;
            var installed = Startup.DriverReady();
            gameMode = Startup.Game(Environment.GetCommandLineArgs().Skip(1), installed, backend);
            if (gameMode.Value && !installed)
            {
                gameMode = false;
                message = L10n.Text("未安装手柄驱动，请在设置中安装。");
            }
        }
        catch (Exception error) when (error is IOException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        { gameMode = false; }
        if (gameMode is true)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                try
                {
                    var info = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException(L10n.Text("接收器路径不可用。"))) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory };
                    info.ArgumentList.Add("--driver");
                    Process.Start(info);
                    Exit();
                    return;
                }
                catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
                { gameMode = false; message = L10n.Text("未获得管理员权限，当前使用输入诊断模式。"); }
            }
        }
        try { window = new MainWindow(gameMode, message); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            window = new Window { Title = L10n.Text("VosPad 配置需要恢复"), Content = new Microsoft.UI.Xaml.Controls.StackPanel
            {
                Padding = new(32), Spacing = 16, Children = {
                    new Microsoft.UI.Xaml.Controls.TextBlock { Text = L10n.Text("接收器无法读取配置。"), FontSize = 24 },
                    new Microsoft.UI.Xaml.Controls.TextBlock { Text = L10n.Text("请先备份 %LOCALAPPDATA%/PadCraft，检查 Windows 用户身份和安装文件；参见安装与排障文档。"), TextWrapping = TextWrapping.Wrap },
                },
            } };
        }
        window.Activate();
    }
}
