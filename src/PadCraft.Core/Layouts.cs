using VosPad.Localization;
namespace PadCraft.Core;

public sealed record Theme(string Material, string ShellColor, string AccentColor, string Lighting = "soft-studio", double Reflection = 0.35);
public sealed record Control(string Id, string Type, string Mapping, double X, double Y,
    double Width, double Height, double Scale = 1, string Style = "raised-round", string Haptic = "light");
public sealed record PadLayout(int SchemaVersion, string Id, string Name, Theme Theme, List<Control> Controls, bool Locked = true)
{
    private static readonly HashSet<string> Mappings = ["XBOX_A", "XBOX_B", "XBOX_X", "XBOX_Y", "LB", "RB", "LT", "RT", "START", "SELECT", "UP", "DOWN", "LEFT", "RIGHT", "LS", "RS", "LEFT_STICK", "RIGHT_STICK"];
    public void Validate()
    {
        if (Theme is null || Controls is null || Controls.Any(c => c is null) || SchemaVersion != 1 || !ValidId(Id, 64) || string.IsNullOrWhiteSpace(Name) || Name.Length > 64 ||
            Controls.Count is < 1 or > 32 || Controls.Select(c => c.Id).Distinct().Count() != Controls.Count ||
            Theme.Material is not ("matte-plastic" or "titanium" or "transparent-tech") ||
            !Color(Theme.ShellColor) || !Color(Theme.AccentColor) || Theme.Lighting != "soft-studio" || !double.IsFinite(Theme.Reflection) || Theme.Reflection is < 0 or > 1)
            throw new InvalidDataException(L10n.Text("布局版本、名称或主题无效。"));
        foreach (var c in Controls)
        {
            if (!ValidId(c.Id, 48) || !Mappings.Contains(c.Mapping) ||
                c.Type is not ("button" or "stick" or "trigger") ||
                (c.Type == "stick") != (c.Mapping is "LEFT_STICK" or "RIGHT_STICK") ||
                (c.Type == "trigger") != (c.Mapping is "LT" or "RT") ||
                c.Style is not ("raised-round" or "rounded-square") || c.Haptic is not ("off" or "light" or "medium" or "strong") ||
                !double.IsFinite(c.Scale) || c.Scale is < 0.8 or > 1.5 ||
                !double.IsFinite(c.Width) || c.Width is < 0.045 or > 0.35 ||
                !double.IsFinite(c.Height) || c.Height is < 0.08 or > 0.55 ||
                !double.IsFinite(c.X) || !double.IsFinite(c.Y) ||
                c.X < c.Width * c.Scale / 2 || c.X > 1 - c.Width * c.Scale / 2 ||
                c.Y < c.Height * c.Scale / 2 || c.Y > 1 - c.Height * c.Scale / 2)
                throw new InvalidDataException(L10n.Text("控件映射、缩放或安全区域无效。"));
        }
    }
    private static bool ValidId(string? id, int max) => id is { Length: > 0 } && id.Length <= max && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool Color(string? c) => c is { Length: 7 } && c[0] == '#' && c.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

public sealed record Preferences(int TimeoutMs = 300, bool ReducedMotion = false, string Haptic = "medium", double Sensitivity = 1, double Deadzone = 0.08)
{
    public void Validate()
    {
        if (TimeoutMs is < 150 or > 300 || Haptic is not ("off" or "light" or "medium" or "strong") ||
            !double.IsFinite(Sensitivity) || Sensitivity is < 0.5 or > 2 || !double.IsFinite(Deadzone) || Deadzone is < 0 or > 0.3)
            throw new InvalidDataException(L10n.Text("设置超出允许范围。"));
    }
}
