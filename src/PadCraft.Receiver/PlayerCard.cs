using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PadCraft.Core;
using VosPad.Localization;
using Windows.UI;

namespace PadCraft.ReceiverApp;

internal sealed class PlayerCard : Grid
{
    private static readonly SolidColorBrush White = Brush(0xFFFFFF), Surface = Brush(0xF8F9FA),
        Ink = Brush(0x20252C), Muted = Brush(0x586574), Line = Brush(0xDBE0E5),
        Blue = Brush(0x0078D4), Green = Brush(0x19663A);

    private readonly Button choose = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        Background = White, CornerRadius = new(11), Padding = new(0), BorderThickness = new(0),
    };
    private readonly Button more = new()
    {
        Content = new SymbolIcon(Symbol.More), HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center, MinWidth = 32, MinHeight = 32, Padding = new(4),
        Background = Brush(0x000000, 0), BorderThickness = new(0),
    };
    private readonly MenuFlyout menu = new();
    private readonly MenuFlyoutItem kick = new();
    private readonly TextBlock seat = Label(12, Muted);
    private readonly TextBlock name = Label(19, Ink);
    private readonly TextBlock online = Label(12, Green);
    private readonly TextBlock latency = Label(12, Muted);
    private readonly TextBlock paused = Label(12, Muted);
    private readonly Grid footer = new() { ColumnSpacing = 10, IsHitTestVisible = false };
    private readonly record struct CardState(bool Connected, Guid? Device, string? Name, int? Rtt,
        bool TimedOut, bool Selected, string Language);
    private CardState? shown;
    private Guid? menuDevice;
    private string offline = "", waiting = "", viewInput = "";

    public int Slot { get; }
    public PlayerCard(int slot, Action<int> select, Func<int, Guid, Task> disconnect)
    {
        Slot = slot;
        CornerRadius = new(12);
        BorderThickness = new(1);
        Children.Add(choose);
        choose.Click += (_, _) => { if (shown is { Connected: true }) select(Slot); };

        var body = new Grid { Margin = new(15, 8, 15, 14), RowSpacing = 5 };
        for (var i = 0; i < 4; i++) body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Children.Add(body);
        var header = new Grid { ColumnSpacing = 8, MinHeight = 32 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(seat);
        SetColumn(more, 1);
        header.Children.Add(more);
        body.Children.Add(header);
        SetRow(name, 1);
        body.Children.Add(name);

        menu.Items.Add(kick);
        menu.Opening += (_, _) => menuDevice = shown?.Device;
        kick.Click += async (_, _) =>
        {
            if (menuDevice is Guid id && shown is { Connected: true } current && current.Device == id)
                await disconnect(Slot, id);
        };
        more.Flyout = menu;

        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var status = new Grid { ColumnSpacing = 6 };
        status.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        status.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Green, VerticalAlignment = VerticalAlignment.Center });
        SetColumn(online, 1);
        status.Children.Add(online);
        footer.Children.Add(status);
        latency.HorizontalAlignment = HorizontalAlignment.Right;
        SetColumn(latency, 1);
        footer.Children.Add(latency);
        SetRow(footer, 2);
        body.Children.Add(footer);
        SetRow(paused, 3);
        body.Children.Add(paused);
    }

    public void Update(PlayerView player, bool selected)
    {
        int? rtt = player.Rtt is float ms && float.IsFinite(ms) ? (int)MathF.Round(ms) : null;
        var next = new CardState(player.Connected, player.DeviceId, player.Name, rtt, player.TimedOut,
            selected && player.Connected, (CultureInfo.DefaultThreadCurrentUICulture ?? CultureInfo.CurrentUICulture).Name);
        if (shown == next) return;
        var previous = shown;
        shown = next;
        var languageChanged = previous?.Language != next.Language;
        if (languageChanged)
        {
            seat.Text = L10n.Text("玩家 {0}", Slot);
            online.Text = L10n.Text("已连接");
            paused.Text = L10n.Text("输入暂停 · 已归中");
            offline = L10n.Text("未连接");
            waiting = L10n.Text("RTT 待测");
            viewInput = L10n.Text("查看输入");
            kick.Text = L10n.Text("断开连接");
            AutomationProperties.SetName(more, kick.Text);
            ToolTipService.SetToolTip(more, kick.Text);
        }
        if (previous?.Device != next.Device && menuDevice.HasValue)
        {
            menuDevice = null;
            menu.Hide();
        }
        if (previous?.Connected != next.Connected)
        {
            Background = next.Connected ? White : Surface;
            name.Foreground = next.Connected ? Ink : Muted;
            name.FontSize = next.Connected ? 19 : 15;
            name.FontWeight = next.Connected ? FontWeights.SemiBold : FontWeights.Normal;
            choose.Visibility = footer.Visibility = next.Connected ? Visibility.Visible : Visibility.Collapsed;
        }
        if (previous?.Selected != next.Selected) BorderBrush = next.Selected ? Blue : Line;
        if (previous?.Device != next.Device || previous?.Connected != next.Connected)
            more.Visibility = next.Connected && next.Device.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (languageChanged || previous?.Connected != next.Connected || previous?.Name != next.Name)
        {
            name.Text = next.Connected ? next.Name ?? seat.Text : offline;
            AutomationProperties.SetName(choose, $"{viewInput} · {seat.Text} · {name.Text}");
            ToolTipService.SetToolTip(choose, $"{viewInput} · {name.Text}");
        }
        if (languageChanged || previous?.Rtt != next.Rtt)
            latency.Text = next.Rtt.HasValue ? $"{next.Rtt.Value} ms" : waiting;
        paused.Visibility = next.Connected && next.TimedOut ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock Label(double size, Brush color) => new()
    {
        FontSize = size, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2,
        IsHitTestVisible = false,
    };
    private static SolidColorBrush Brush(uint rgb, byte alpha = 255) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}
