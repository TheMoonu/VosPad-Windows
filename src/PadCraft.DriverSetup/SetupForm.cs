using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using VosPad.Localization;

namespace PadCraft.DriverSetup;

public sealed class SetupForm : Form
{
    private readonly CheckBox consent = new() { AutoSize = true, Text = L10n.Text("我同意安装驱动，并将其本地自签名证书加入系统信任存储。") };
    private readonly Button install = new() { AutoSize = true, Padding = new(12, 5, 12, 5) };
    private readonly Button launch = new() { AutoSize = true, Padding = new(12, 5, 12, 5), Text = L10n.Text("启动 VosPad"), Enabled = false };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(580, 0), Margin = new(0, 16, 0, 12) };
    private readonly ProgressBar progress = new() { Width = 570, Style = ProgressBarStyle.Marquee, Visible = false };
    private readonly bool preview;
    private bool running;

    public SetupForm(bool preview = false)
    {
        this.preview = preview;
        RightToLeft = L10n.IsRtl ? RightToLeft.Yes : RightToLeft.No;
        RightToLeftLayout = L10n.IsRtl;
        Text = L10n.Text("VosPad · 虚拟手柄驱动安装");
        ClientSize = new(640, 560);
        MinimumSize = new(660, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(243, 243, 243);
        Icon = Icon.ExtractAssociatedIcon(Path.Combine(AppContext.BaseDirectory, "PadCraft.DriverSetup.exe"));
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new(26) };
        body.Controls.Add(new Label { AutoSize = true, Font = new(Font.FontFamily, 20, FontStyle.Bold), Text = L10n.Text("手柄驱动安装"), Margin = new(0, 0, 0, 16) });
        body.Controls.Add(new Label { AutoSize = true, MaximumSize = new(570, 0), Text = L10n.Text("驱动：HIDMaestro 1.11.0"), Margin = new(0, 0, 0, 14) });
        body.Controls.Add(new Label { AutoSize = true, MaximumSize = new(570, 0), Text = L10n.Text("驱动签名证书：HIDMaestroTestCert，存储于本机 My / Root / TrustedPublisher。维护前请退出 VosPad 和其他使用此驱动的软件。"), Margin = new(0, 0, 0, 14) });
        consent.Visible = Setup.IsAdmin;
        body.Controls.Add(consent);
        install.Text = Setup.IsAdmin ? L10n.Text("安装虚拟手柄驱动") : L10n.Text("以管理员身份继续");
        install.Enabled = !preview && !Setup.IsAdmin;
        consent.CheckedChanged += (_, _) => install.Enabled = !preview && !running && consent.Checked;
        install.Click += async (_, _) => await Apply();
        launch.Click += (_, _) => OpenReceiver();
        body.Controls.Add(install);
        body.Controls.Add(status);
        body.Controls.Add(progress);
        body.Controls.Add(launch);
        Controls.Add(body);
        FormClosing += (_, args) => { if (running) args.Cancel = true; };
        if (preview)
        {
            status.Text = L10n.Text("界面预览：安装已禁用，不调用驱动 SDK 或修改系统。");
            var timer = new System.Windows.Forms.Timer { Interval = 3000 };
            timer.Tick += (_, _) => { timer.Stop(); timer.Dispose(); Close(); };
            Shown += (_, _) => timer.Start();
        }
    }

    private async Task Apply()
    {
        if (preview || running) return;
        if (!Setup.IsAdmin)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException(L10n.Text("安装程序路径不可用。")))
                    { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
                Close();
            }
            catch (Win32Exception error) { status.Text = error.NativeErrorCode == 1223 ? L10n.Text("管理员授权已取消，系统未执行驱动安装。可再次继续。") : error.Message; }
            return;
        }
        if (!consent.Checked) return;
        running = true;
        install.Enabled = false;
        consent.Enabled = false;
        progress.Visible = true;
        status.Text = L10n.Text("正在安装驱动，请等待完成。");
        try
        {
            await Task.Run(() => Setup.Install(consent: true));
            status.Text = L10n.Text("驱动已安装。");
            launch.Enabled = true;
        }
        catch (Exception error)
        {
            status.Text = L10n.Text("驱动安装未完成，接收器仍可用于诊断。请检查错误后重试；本次已执行的系统变更可能保留。\n") + error.Message;
        }
        finally
        {
            progress.Visible = false;
            running = false;
            consent.Enabled = true;
            install.Enabled = consent.Checked;
        }
    }

    private void OpenReceiver()
    {
        try
        {
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = registry.OpenSubKey(@"SOFTWARE\PadCraft\Installation");
            var directory = key?.GetValue("Location") as string ?? throw new IOException(L10n.Text("无法读取 VosPad 安装位置，请修复安装。"));
            var receiver = Path.Combine(directory, "PadCraft.Receiver.exe");
            var info = new ProcessStartInfo(receiver) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(receiver) };
            info.ArgumentList.Add("--driver");
            Process.Start(info);
            Close();
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException) { status.Text = error.Message; }
    }
}
