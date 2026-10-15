using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PadCraft.Contracts;
using Windows.UI;
using VosPad.Localization;

namespace PadCraft.ReceiverApp;

/// Read-only logical input display. One scale keeps circular controls round;
/// geometry and colors do not depend on a phone layout or material preset.
public sealed class PadCanvas : Canvas
{
    private sealed record Key(Border Body, TextBlock Text);
    private sealed record Stick(Border Ring, Border Cap, TextBlock Text, double Travel);
    private sealed record Trigger(Border Body, TextBlock Text, Border Fill, double Width);
    private readonly Dictionary<string, Key> keys = [];
    private readonly Dictionary<string, Stick> sticks = [];
    private readonly Dictionary<string, Trigger> triggers = [];
    private readonly SolidColorBrush white = Brush(0xFFFFFF);
    private readonly SolidColorBrush ink = Brush(0x344054);
    private readonly SolidColorBrush muted = Brush(0x667085);
    private readonly SolidColorBrush line = Brush(0xD7DEE8);
    private readonly SolidColorBrush track = Brush(0xE3E9F1);
    private readonly SolidColorBrush surface = Brush(0xEFF3F8);
    private readonly SolidColorBrush blue = Brush(0x0078D4);
    private readonly SolidColorBrush tint = Brush(0xE8F3FC);
    private PadState? state;
    private double scale, left, top;

    private static readonly (string Map, double X, double Y, double W, double H, bool Round)[] Keys =
    [
        ("LB", 204, 32, 90, 30, false), ("RB", 436, 32, 90, 30, false),
        ("SELECT", 292, 126, 34, 34, true), ("START", 348, 126, 34, 34, true),
        ("UP", 228, 196, 30, 30, false), ("DOWN", 228, 260, 30, 30, false),
        ("LEFT", 196, 228, 30, 30, false), ("RIGHT", 260, 228, 30, 30, false),
        ("XBOX_Y", 524, 84, 40, 40, true), ("XBOX_X", 482, 126, 40, 40, true),
        ("XBOX_B", 566, 126, 40, 40, true), ("XBOX_A", 524, 168, 40, 40, true),
    ];
    private static readonly Dictionary<string, int> Bits = new()
    {
        ["UP"] = 1, ["DOWN"] = 2, ["LEFT"] = 4, ["RIGHT"] = 8,
        ["SELECT"] = 32, ["START"] = 16, ["LS"] = 64, ["RS"] = 128,
        ["LB"] = 256, ["RB"] = 512,
        ["XBOX_A"] = 4096, ["XBOX_B"] = 8192, ["XBOX_X"] = 16384, ["XBOX_Y"] = 32768,
    };

    public PadCanvas() { IsHitTestVisible = false; SizeChanged += (_, _) => Render(); }
    public void SetState(PadState? input) { state = input; Paint(); }
    public void RefreshText() => Render();
    private static SolidColorBrush Brush(uint rgb) => new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    private static double Safe(float value, double min, double max) => float.IsFinite(value) ? Math.Clamp(value, min, max) : 0;

    private void Render()
    {
        Children.Clear(); keys.Clear(); sticks.Clear(); triggers.Clear();
        if (ActualWidth < 1 || ActualHeight < 1) return;
        scale = Math.Min(ActualWidth / 640, ActualHeight / 300);
        left = (ActualWidth - 640 * scale) / 2;
        top = (ActualHeight - 300 * scale) / 2;
        foreach (var c in Keys)
        {
            var label = c.Map.StartsWith("XBOX_", StringComparison.Ordinal) ? c.Map[5..] : c.Map switch
            {
                "SELECT" => "▢", "START" => "≡", "UP" => "↑", "DOWN" => "↓", "LEFT" => "←", "RIGHT" => "→", _ => c.Map,
            };
            var text = Text(label, c.Round ? 17 : 12, ink);
            var body = Body(c.W, c.H, c.Round ? c.W / 2 : 7, white);
            body.Child = text;
            Place(body, c.X, c.Y, c.W, c.H);
            keys[c.Map] = new(body, text);
        }
        AddTrigger("LT", 90);
        AddTrigger("RT", 550);
        AddStick("LS", 140, 126, L10n.Text("左摇杆"));
        AddStick("RS", 408, 222, L10n.Text("右摇杆"));
        Paint();
    }

    private TextBlock Text(string label, double size, Brush color) => new()
    {
        Text = label, FontSize = Math.Max(9, size * scale), Foreground = color,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private Border Body(double width, double height, double radius, Brush background) => new()
    {
        Width = width * scale, Height = height * scale, CornerRadius = new(radius * scale),
        Background = background, BorderBrush = line, BorderThickness = new(1),
    };

    private void Place(FrameworkElement element, double x, double y, double width, double height)
    {
        SetLeft(element, left + (x - width / 2) * scale);
        SetTop(element, top + (y - height / 2) * scale);
        Children.Add(element);
    }

    private void AddTrigger(string mapping, double x)
    {
        var text = Text(mapping, 12, ink);
        var body = Body(90, 30, 7, white); body.Child = text;
        Place(body, x, 32, 90, 30);
        var background = new Border { Width = 90 * scale, Height = 4 * scale, CornerRadius = new(2 * scale), Background = track };
        var fill = new Border { Height = 4 * scale, CornerRadius = new(2 * scale), Background = blue, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        background.Child = fill; Place(background, x, 53, 90, 4);
        triggers[mapping] = new(body, text, fill, 90 * scale);
    }

    private void AddStick(string mapping, double x, double y, string label)
    {
        var ring = Body(88, 88, 44, surface);
        var grid = new Grid();
        grid.Children.Add(new Border { Width = 1, Height = 64 * scale, Background = track, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        grid.Children.Add(new Border { Width = 64 * scale, Height = 1, Background = track, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var text = Text(mapping, 12, ink);
        var cap = Body(42, 42, 21, white);
        cap.Child = text; cap.HorizontalAlignment = HorizontalAlignment.Center; cap.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(cap); ring.Child = grid;
        Place(ring, x, y, 88, 88);
        var caption = Text(label, 11, muted); caption.Width = 88 * scale; caption.Height = 20 * scale;
        Place(caption, x, y + 58, 88, 20);
        sticks[mapping] = new(ring, cap, text, 19 * scale);
    }

    private bool Pressed(string mapping) => state is not null && (state.Buttons & Bits.GetValueOrDefault(mapping)) != 0;
    private void Paint()
    {
        foreach (var (mapping, key) in keys)
        {
            var down = Pressed(mapping);
            key.Body.Background = down ? blue : white;
            key.Body.BorderBrush = down ? blue : line;
            key.Text.Foreground = down ? white : ink;
        }
        foreach (var (mapping, trigger) in triggers)
        {
            var value = Safe(mapping == "LT" ? state?.LeftTrigger ?? 0 : state?.RightTrigger ?? 0, 0, 1);
            trigger.Fill.Width = trigger.Width * value;
            trigger.Body.Background = value > 0.01 ? tint : white;
            trigger.Body.BorderBrush = value > 0.01 ? blue : line;
            trigger.Text.Foreground = value > 0.01 ? blue : ink;
        }
        foreach (var (mapping, stick) in sticks)
        {
            var axis = mapping == "LS" ? state?.Left : state?.Right;
            var x = Safe(axis?.X ?? 0, -1, 1); var y = Safe(axis?.Y ?? 0, -1, 1);
            var length = Math.Sqrt(x * x + y * y);
            var distance = stick.Travel / Math.Max(1, length);
            stick.Cap.Translation = new((float)(x * distance), (float)(-y * distance), 0);
            var down = Pressed(mapping);
            stick.Ring.BorderBrush = down || length > 0.04 ? blue : line;
            stick.Cap.Background = down ? blue : white;
            stick.Cap.BorderBrush = down || length > 0.04 ? blue : line;
            stick.Text.Foreground = down ? white : ink;
        }
    }
}
