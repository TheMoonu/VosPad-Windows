using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PadCraft.Core;
using PadCraft.Desktop;
using QRCoder;
using VosPad.Localization;
using Button = Microsoft.UI.Xaml.Controls.Button;
using ReceiverService = PadCraft.Core.Receiver;

namespace PadCraft.ReceiverApp;

public sealed partial class MainWindow : Window
{
    private readonly Store store;
    private readonly ReceiverService receiver;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Tray tray;
    private readonly Texts texts = new();
    private bool changingLanguage;
    private bool ready, refreshing, exiting, showingLegal;
    private bool? statusRunning;
    private IReadOnlyList<LogEntry> visibleLogs = [];
    private static readonly PlayerView[] EmptySeats = Enumerable.Range(1, 4).Select(slot => new PlayerView(slot, false)).ToArray();
    private IReadOnlyList<PlayerView> visiblePlayers = EmptySeats;
    private readonly PlayerCard[] playerCards;
    private (int Slot, int Count, bool Connected, bool Paused, bool Running, bool DriverReady, string? Error)? playerHeader;
    private int selectedSlot = 1, tick;
    private DateTimeOffset qrExpiry;
    private readonly bool? gameMode;
    private readonly string? startupMessage;
    public MainWindow(bool? gameMode = null, string? startupMessage = null)
    {
        this.gameMode = gameMode;
        this.startupMessage = startupMessage;
        Microsoft.UI.Xaml.Application.Current.Resources["Texts"] = texts;
        InitializeComponent();
        Navigation.FlowDirection = L10n.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        VersionText.Text = L10n.Text("版本 {0}", ReadVersion());
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "PadCraft.ico"));
        AppWindow.Resize(new(1360, 980));
        store = new Store();
        receiver = new(store, (id, open) => new BluetoothHost(id, action => DispatcherQueue.TryEnqueue(() => action()), open));
        playerCards = EmptySeats.Select(p => new PlayerCard(p.Slot, SelectPlayer, DisconnectPlayer)).ToArray();
        foreach (var card in playerCards) PlayerGrid.Children.Add(card);
        ArrangePlayers(PlayerGrid.ActualWidth);
        ShowPlayers(EmptySeats);
        tray = new(() => DispatcherQueue.TryEnqueue(() => { AppWindow.Show(); Activate(); }),
            () => DispatcherQueue.TryEnqueue(async () => await Exit()));
        AppWindow.Closing += (_, e) => { if (!exiting) { e.Cancel = true; AppWindow.Hide(); } };
        timer.Tick += async (_, _) => await Refresh();
        ((FrameworkElement)Content).Loaded += async (_, _) => await Init();
    }
    private async Task Init()
    {
        if (ready) return;
        var config = store.Data.Config;
        if (gameMode is not null)
        {
            var bridge = SupportFile("PadCraft.DriverBridge.exe");
            var available = File.Exists(bridge);
            if (gameMode.Value && !available) Notify(L10n.Text("安装目录缺少驱动桥，请修复安装；当前使用诊断模式。"), InfoBarSeverity.Error);
            config = config with { Backend = gameMode.Value && available ? "hidmaestro" : "diagnostic", BridgePath = available ? bridge : null };
            await store.Save(data => data with { Config = config });
        }
        var addresses = ReceiverService.Addresses();
        if (!addresses.Contains(config.Address) && (addresses.Count > 0 || config.Address != "127.0.0.1"))
        {
            config = config with { Address = addresses.FirstOrDefault() ?? "127.0.0.1" };
            await store.Save(d => d with { Config = config });
        }
        PcName.Text = config.Name;
        BluetoothSwitch.IsOn = config.Bluetooth;
        AddressBox.ItemsSource = addresses.Count > 0 ? addresses : new[] { "127.0.0.1" };
        AddressBox.SelectedItem = config.Address;
        PortBox.Value = config.Port;
        BackendBox.SelectedIndex = config.Backend == "hidmaestro" ? 1 : 0;
        var bundledBridge = SupportFile("PadCraft.DriverBridge.exe");
        BridgePath.Text = config.BridgePath ?? (File.Exists(bundledBridge) ? bundledBridge : "");
        TimeoutBox.Value = store.Data.Preferences.TimeoutMs;
        LanguageBox.ItemsSource = L10n.Options();
        LanguageBox.SelectedItem = ((LanguageChoice[])LanguageBox.ItemsSource).First(item => item.Code == L10n.Choice);
        ready = true;
        RefreshDevices();
        await Attempt(async () => { await receiver.Start(); await ShowQr(); });
        if (startupMessage is not null && receiver.Running) Notify(startupMessage, InfoBarSeverity.Warning);
        timer.Start();
    }
    private async Task Attempt(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or System.Net.Sockets.SocketException or ArgumentException or System.ComponentModel.Win32Exception)
        { Notify(e.Message, InfoBarSeverity.Error); }
    }
    private async void BluetoothChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || exiting) return;
        BluetoothSwitch.IsEnabled = false;
        try
        {
            await Attempt(async () =>
            {
                await receiver.SetBluetooth(BluetoothSwitch.IsOn);
                if (receiver.Running) await ShowQr();
            });
            BluetoothStatus.Text = receiver.BluetoothStatus;
        }
        finally { BluetoothSwitch.IsEnabled = true; }
    }
    private void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    { Notice.Message = message; Notice.Severity = severity; Notice.IsOpen = true; }
    private async void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingLanguage || LanguageBox.SelectedItem is not LanguageChoice language) return;
        changingLanguage = true;
        try
        {
            await Attempt(async () =>
            {
                var saved = L10n.Use(language.Code, save: true);
                texts.Refresh();
                Navigation.FlowDirection = L10n.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                VersionText.Text = L10n.Text("版本 {0}", ReadVersion());
                InputPad.RefreshText(); tray.Refresh(); RefreshDevices();
                statusRunning = null; playerHeader = null; tick = 9;
                LanguageBox.ItemsSource = L10n.Options();
                LanguageBox.SelectedItem = ((LanguageChoice[])LanguageBox.ItemsSource).First(item => item.Code == L10n.Choice);
                await Refresh();
                if (!saved) Notify(L10n.Text("无法保存语言设置。"), InfoBarSeverity.Warning);
            });
        }
        finally { changingLanguage = false; }
    }
    private void Page(int index)
    {
        if (index is < 0 or > 4) return;
        var item = Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>().FirstOrDefault(value => value.Tag?.ToString() == index.ToString());
        if (item is not null && !ReferenceEquals(Navigation.SelectedItem, item)) Navigation.SelectedItem = item;
        HomePane.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        DevicesPane.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPane.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        AboutPane.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        LogsPane.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (index == 1) RefreshDevices();
        if (index == 4) RefreshLogs();
    }
    private void NavChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!ready) return;
        if (args.IsSettingsSelected) { Page(2); return; }
        if (args.SelectedItem is NavigationViewItem item && int.TryParse(item.Tag?.ToString(), out var index)) Page(index);
    }
    private async void NavInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag?.ToString() == "exit") await Exit();
    }
    private void InputSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 820;
        PairColumn.Width = new(wide ? 290 : 0);
        InputSection.ColumnSpacing = wide ? 20 : 0;
        InputSection.RowSpacing = wide ? 0 : 20;
        Grid.SetColumn(PairingCard, wide ? 1 : 0);
        Grid.SetRow(PairingCard, wide ? 0 : 1);
    }
    private void PlayerSizeChanged(object sender, SizeChangedEventArgs e) => ArrangePlayers(e.NewSize.Width);
    private void ArrangePlayers(double width)
    {
        const int minCardWidth = 220;
        var gap = PlayerGrid.ColumnSpacing;
        var columns = width >= 4 * minCardWidth + 3 * gap ? 4 : width >= 2 * minCardWidth + gap ? 2 : 1;
        if (PlayerGrid.Children.Count == 0 || PlayerGrid.ColumnDefinitions.Count == columns) return;
        PlayerGrid.ColumnDefinitions.Clear();
        PlayerGrid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) PlayerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
        for (var i = 0; i < playerCards.Length / columns; i++) PlayerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var card in playerCards)
        {
            Grid.SetRow(card, (card.Slot - 1) / columns);
            Grid.SetColumn(card, (card.Slot - 1) % columns);
        }
    }
    private void SelectPlayer(int slot)
    {
        if (slot == selectedSlot || !visiblePlayers[slot - 1].Connected) return;
        selectedSlot = slot;
        ShowPlayers(visiblePlayers);
    }
    private async Task DisconnectPlayer(int slot, Guid deviceId)
    {
        if (receiver.Sessions is not { } sessions) return;
        await Attempt(() => sessions.Kick(slot, 4003, deviceId));
        await Refresh();
    }
    private void ShowPlayers(IReadOnlyList<PlayerView> players)
    {
        visiblePlayers = players;
        var selected = players[selectedSlot - 1];
        if (!selected.Connected)
        {
            selected = players.FirstOrDefault(p => p.Connected) ?? players[0];
            selectedSlot = selected.Slot;
        }
        var sessions = receiver.Sessions;
        InputPad.SetState(selected.State);
        foreach (var p in players) playerCards[p.Slot - 1].Update(p, p.Connected && p.Slot == selectedSlot);
        var count = players.Count(p => p.Connected);
        var header = (selectedSlot, count, selected.Connected, selected.TimedOut, sessions is not null,
            sessions?.Backend.Ready == true, sessions?.Backend.Error);
        if (playerHeader == header) return;
        playerHeader = header;
        InputPlayer.Text = L10n.Text("玩家 {0}", selectedSlot);
        InputHint.Text = sessions is null ? L10n.Text("服务未启动") : !selected.Connected ? L10n.Text("未连接") :
            selected.TimedOut ? L10n.Text("输入暂停 · 已归中") :
            sessions.Backend.Ready ? L10n.Text("Xbox 类型控制器") : sessions.Backend.Error ?? L10n.Text("诊断模式");
        PlayerCount.Text = L10n.Text("{0} / 4 已连接", count);
    }
    private async void DriverClick(object sender, RoutedEventArgs e) => await Attempt(async () =>
    {
        var path = SupportFile("PadCraft.DriverSetup.exe");
        if (!File.Exists(path)) throw new IOException(L10n.Text("驱动安装程序缺失，请修复安装。"));
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) });
        await Exit();
    });
    private async Task Refresh()
    {
        if (refreshing || exiting) return;
        refreshing = true;
        try
        {
            if (statusRunning != receiver.Running)
            {
                statusRunning = receiver.Running;
                StatusText.Text = receiver.Running ? L10n.Text("接收服务运行中") : L10n.Text("服务未启动");
                StatusText.Foreground = new SolidColorBrush(Color(receiver.Running ? "#166534" : "#616161"));
                StatusDot.Fill = new SolidColorBrush(Color(receiver.Running ? "#16A34A" : "#808080"));
                StatusBadge.Background = new SolidColorBrush(Color(receiver.Running ? "#E8F5EC" : "#EBEBEB"));
                StatusBadge.BorderBrush = new SolidColorBrush(Color(receiver.Running ? "#B7DEC2" : "#DADADA"));
            }
            var sessions = receiver.Sessions;
            if (sessions is null)
            {
                RefreshLogs();
                ShowPlayers(EmptySeats);
                QrImage.Source = null; QrHint.Text = L10n.Text("启动接收器后生成配对码");
                return;
            }
            var players = await sessions.Snapshot();
            if (!ReferenceEquals(sessions, receiver.Sessions)) return;
            ShowPlayers(players);
            if (++tick % 10 != 0) return;
            BluetoothStatus.Text = receiver.BluetoothStatus;
            NetworkText.Text = $"{store.Data.Config.Name}\n{store.Data.Config.Address}:{store.Data.Config.Port} · TLS";
            QrHint.Text = receiver.PairActive && qrExpiry > DateTimeOffset.Now ? L10n.Text("一次性配对码 · {0}s 后过期", (int)(qrExpiry - DateTimeOffset.Now).TotalSeconds) : L10n.Text("配对码已使用或过期，请刷新");
            if (!receiver.PairActive || qrExpiry <= DateTimeOffset.Now) QrImage.Source = null;
            RefreshLogs();
        }
        finally { refreshing = false; }
    }
    private static Windows.UI.Color Color(string hex) => Windows.UI.Color.FromArgb(255, Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
    private static string SupportFile(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PadCraftSupport", name);
    private void RefreshLogs()
    {
        if (LogsPane.Visibility != Visibility.Visible) return;
        var entries = receiver.Sessions?.Events ?? Array.Empty<LogEntry>();
        if (visibleLogs.SequenceEqual(entries)) return;
        visibleLogs = entries;
        EventList.Children.Clear();
        foreach (var log in entries)
        {
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new(86) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = log.At.ToString("HH:mm:ss"), FontSize = 13, FlowDirection = FlowDirection.LeftToRight,
                Foreground = new SolidColorBrush(Color("#667085")),
            });
            var message = new TextBlock
            {
                Text = log.Message, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Foreground = new SolidColorBrush(log.Warning ? Color("#9D5D00") : Color("#344054")),
            };
            Grid.SetColumn(message, 1);
            row.Children.Add(message);
            EventList.Children.Add(row);
        }
    }
    private async Task ShowQr()
    {
        var code = await receiver.Issue();
        using var qr = QRCodeGenerator.GenerateQrCode(JsonSerializer.Serialize(code, Protocol.Json), QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(png.GetGraphic(5)); await writer.StoreAsync(); await writer.FlushAsync(); }
        stream.Seek(0);
        var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream); QrImage.Source = bitmap;
        qrExpiry = DateTimeOffset.Now.AddSeconds(120);
    }
    private async void QrClick(object sender, RoutedEventArgs e) => await Attempt(ShowQr);
    private async Task Export(string text, string name)
    {
        var path = Dialogs.Save(WinRT.Interop.WindowNative.GetWindowHandle(this), name);
        if (path is not null) await File.WriteAllTextAsync(path, text, System.Text.Encoding.UTF8);
    }
    private void RefreshDevices()
    {
        DeviceList.Children.Clear();
        DeviceCount.Text = L10n.Text("{0} 台设备", store.Data.Devices.Count);
        if (store.Data.Devices.Count == 0)
        {
            DeviceList.Children.Add(DeviceCard(new TextBlock { Text = L10n.Text("暂无设备"), Foreground = new SolidColorBrush(Color("#667085")) }));
        }
        foreach (var device in store.Data.Devices.OrderByDescending(d => d.SeenAt))
        {
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new(48) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new Border
            {
                Width = 48, Height = 48, CornerRadius = new(12), Background = new SolidColorBrush(Color("#EFF3F8")),
                Child = new SymbolIcon { Symbol = Symbol.CellPhone, Foreground = new SolidColorBrush(Color("#0078D4")) },
            });
            var info = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = device.Name, FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            info.Children.Add(new TextBlock { Text = L10n.Text("最近连接 {0:yyyy/MM/dd HH:mm}", device.SeenAt.ToLocalTime()), FontSize = 12, Foreground = new SolidColorBrush(Color("#667085")), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(info, 1); row.Children.Add(info);
            var remove = new Button { Content = L10n.Text("撤销授权"), VerticalAlignment = VerticalAlignment.Center };
            remove.Click += async (_, _) => await Attempt(async () =>
            {
                if (receiver.Sessions is { } sessions) await sessions.Revoke(device.Id);
                else await store.Save(d => d with { Devices = d.Devices.Where(t => t.Id != device.Id).ToList() });
                RefreshDevices();
            });
            Grid.SetColumn(remove, 2); row.Children.Add(remove);
            DeviceList.Children.Add(DeviceCard(row));
        }
    }
    private static Border DeviceCard(UIElement child) => new()
    {
        Child = child, Background = new SolidColorBrush(Colors.White), CornerRadius = new(14), Padding = new(20),
        BorderThickness = new(1), BorderBrush = new SolidColorBrush(Color("#E5E9EF")),
    };
    private static string ReadVersion()
    {
        var assembly = typeof(MainWindow).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        return assembly.GetName().Version?.ToString(3) ?? L10n.Text("未知版本");
    }
    private async void TermsClick(object sender, RoutedEventArgs e) => await Attempt(() => ShowLegal(false));
    private async void PrivacyClick(object sender, RoutedEventArgs e) => await Attempt(() => ShowLegal(true));
    private async Task ShowLegal(bool privacy)
    {
        if (showingLegal) return;
        showingLegal = true;
        try
        {
            var text = L10n.Policy(privacy);
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                FlowDirection = L10n.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                Title = privacy ? L10n.Text("隐私政策") : L10n.Text("用户协议"), CloseButtonText = L10n.Text("关闭"), DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock { Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 576 },
                },
            };
            await dialog.ShowAsync();
        }
        finally { showingLegal = false; }
    }
    private async void RestartClick(object sender, RoutedEventArgs e) => await Attempt(async () =>
    {
        if (!double.IsFinite(PortBox.Value) || PortBox.Value != Math.Floor(PortBox.Value)) throw new InvalidDataException(L10n.Text("请输入整数端口。"));
        var config = new ReceiverConfig(PcName.Text.Trim(), AddressBox.SelectedItem as string ?? "127.0.0.1", (int)PortBox.Value, BackendBox.SelectedIndex == 1 ? "hidmaestro" : "diagnostic", BridgePath.Text.Trim(), BluetoothSwitch.IsOn);
        if (string.IsNullOrWhiteSpace(config.Name) || config.Name.Length > 64 || config.Port is < 1024 or > 65535) throw new InvalidDataException(L10n.Text("电脑名称或端口无效。"));
        if (config.Backend == "hidmaestro" && !File.Exists(config.BridgePath)) throw new InvalidDataException(L10n.Text("请先选择有效的驱动桥文件。"));
        await receiver.DisposeAsync(); await store.Save(d => d with { Config = config }); await receiver.Start(); await ShowQr(); Notify(L10n.Text("接收服务已重启。"));
    });
    private async void PrefsClick(object sender, RoutedEventArgs e) => await Attempt(async () =>
    {
        if (!double.IsFinite(TimeoutBox.Value) || TimeoutBox.Value != Math.Floor(TimeoutBox.Value)) throw new InvalidDataException(L10n.Text("请输入整数超时值。"));
        var prefs = store.Data.Preferences with { TimeoutMs = (int)TimeoutBox.Value }; prefs.Validate(); await store.Save(d => d with { Preferences = prefs }); Notify(L10n.Text("设置已保存。"));
    });
    private void JoyClick(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("control.exe", "joy.cpl") { UseShellExecute = true });
    private async void DiagnosticClick(object sender, RoutedEventArgs e) => await Attempt(async () =>
    {
        var players = receiver.Sessions is { } sessions ? await sessions.Snapshot() : [];
        var anonymous = players.Select(p => p with { Name = null, DeviceId = null });
        await Export(JsonSerializer.Serialize(new { version = ReadVersion(), backend = receiver.Sessions?.Backend.Name, driverReady = receiver.Sessions?.Backend.Ready ?? false, players = anonymous, measurement = "P95: receiver to driver bridge only; RTT: client reported" }, Protocol.Json), "vospad-diagnostics");
    });
    private async Task Exit()
    {
        if (exiting) return; exiting = true; timer.Stop(); tray.Dispose();
        await receiver.DisposeAsync(); Close();
    }
}
