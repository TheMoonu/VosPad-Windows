using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;

namespace VosPad.Localization;

public sealed record LanguageChoice(string Code, string Name);
public sealed class Texts : INotifyPropertyChanged
{
    public string this[string key] => L10n.Text(key);
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new("Item[]"));
}

// Shared by all Windows components. Only UI culture changes; Windows regional
// number/date formatting and protocol serialization remain independent.
public static class L10n
{
    private const uint LanguageName = 0x8;
    private const string UserKey = @"Software\PadCraft\Localization";
    private const string InstallKey = @"Software\PadCraft\Installation";
    private sealed record Catalog(Dictionary<string, Dictionary<string, string>> Strings,
        Dictionary<string, Dictionary<string, string>> Legal, List<LanguageChoice> Languages);
    private static readonly Catalog table = Load();
    private static readonly string original = CultureInfo.CurrentUICulture.Name;
    public static string Choice { get; private set; } = "system";
    public static string Code => Match((CultureInfo.DefaultThreadCurrentUICulture ?? CultureInfo.CurrentUICulture).Name) ?? Detect();
    public static bool IsRtl => Code is "ar" or "he" or "ur";

    private static Catalog Load()
    {
        using var stream = typeof(L10n).Assembly.GetManifestResourceStream("VosPad.Localization")
            ?? throw new IOException("Missing embedded localization resources.");
        return JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Invalid localization resources.");
    }
    public static bool Valid(string code) => code == "system" || table.Languages.Any(item => item.Code == code);
    public static LanguageChoice[] Options() => [new("system", Text("跟随系统")), .. table.Languages.OrderByDescending(item => item.Code == Detect())];
    public static void Init()
    {
        var stored = Read(RegistryHive.CurrentUser, UserKey)
            ?? Read(RegistryHive.LocalMachine, InstallKey) ?? "system";
        Use(Valid(stored) ? stored : "system");
    }
    private static string? Read(RegistryHive hive, string path)
    {
        try
        {
            using var registry = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = registry.OpenSubKey(path);
            return key?.GetValue("Language") as string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }
    public static bool Use(string choice, bool save = false)
    {
        if (!Valid(choice)) throw new ArgumentException("Unsupported language.", nameof(choice));
        var culture = CultureInfo.GetCultureInfo(choice == "system" ? Detect() : choice);
        Choice = choice;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        if (!save) return true;
        try
        {
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = registry.CreateSubKey(UserKey);
            if (key is null) return false;
            key.SetValue("Language", choice, RegistryValueKind.String);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return false; }
    }
    public static string Text(string key, params object?[] args)
    {
        var value = table.Strings.TryGetValue(key, out var row) ? row.GetValueOrDefault(Code, row.GetValueOrDefault("en", key)) : key;
        return args.Length == 0 ? value : string.Format(CultureInfo.CurrentCulture, value, args);
    }
    public static string Policy(bool privacy) => table.Legal[privacy ? "privacy" : "terms"][Code];
    public static string Detect()
    {
        if (OperatingSystem.IsWindows())
        {
            uint count = 0, length = 0;
            // The sizing call is expected to fail with ERROR_INSUFFICIENT_BUFFER.
            _ = GetLanguagesSize(LanguageName, ref count, IntPtr.Zero, ref length);
            if (length is > 0 and <= 4096)
            {
                var buffer = new char[length];
                if (GetLanguages(LanguageName, ref count, buffer, ref length))
                    foreach (var language in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                        if (Match(language) is { } match) return match;
            }
        }
        return Match(original) ?? Region(CurrentRegion()) ?? "en";
    }
    public static string? Match(string identifier)
    {
        var value = identifier.Replace('_', '-').ToLowerInvariant();
        var region = CurrentRegion();
        if (value.StartsWith("zh-hant", StringComparison.Ordinal) || value is "zh-tw" or "zh-hk" or "zh-mo") return "zh-Hant-HK";
        if (value == "zh") return region is "TW" or "HK" or "MO" ? "zh-Hant-HK" : "zh-Hans";
        if (value.StartsWith("zh-", StringComparison.Ordinal)) return "zh-Hans";
        if (value is "es" or "pt") return value == "pt" ? (region == "BR" ? "pt-BR" : "pt-PT") : (Region(region) == "es-MX" ? "es-MX" : "es-ES");
        if (value.StartsWith("es-", StringComparison.Ordinal)) return value == "es-es" ? "es-ES" : "es-MX";
        if (value.StartsWith("pt-", StringComparison.Ordinal)) return value == "pt-br" ? "pt-BR" : "pt-PT";
        if (value == "no" || value.StartsWith("no-", StringComparison.Ordinal)) return "nb";
        if (value == "iw" || value.StartsWith("iw-", StringComparison.Ordinal)) return "he";
        return table.Languages.FirstOrDefault(item => value == item.Code.ToLowerInvariant() || value.Split('-')[0] == item.Code.ToLowerInvariant())?.Code;
    }
    private static string? Region(string region) => region switch
    {
        "CN" => "zh-Hans", "TW" or "HK" or "MO" => "zh-Hant-HK",
        "US" or "GB" or "IE" or "AU" or "NZ" or "CA" or "SG" => "en",
        "FR" or "MC" or "BE" or "LU" => "fr", "DE" or "AT" or "LI" or "CH" => "de",
        "IT" or "SM" or "VA" => "it", "NL" => "nl", "ES" => "es-ES", "AD" => "ca",
        "PT" => "pt-PT", "BR" => "pt-BR",
        "MX" or "AR" or "CO" or "CL" or "PE" or "VE" or "EC" or "UY" or "PY" or "BO" or "CR" or "PA" or "GT" or "HN" or "NI" or "SV" or "DO" or "PR" => "es-MX",
        "GR" or "CY" => "el", "DK" => "da", "NO" => "nb", "SE" => "sv", "FI" => "fi",
        "CZ" => "cs", "SK" => "sk", "PL" => "pl", "SI" => "sl", "HR" => "hr", "TR" => "tr",
        "JP" => "ja", "KR" => "ko", "MY" => "ms", "IL" => "he", "VN" => "vi", "TH" => "th",
        "BD" => "bn", "PK" => "ur", "IN" => "hi", _ => null,
    };
    private static string CurrentRegion()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToUpperInvariant(); }
        catch (ArgumentException) { return "US"; }
    }
    [DllImport("kernel32.dll", EntryPoint = "GetUserPreferredUILanguages", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLanguagesSize(uint flags, ref uint count, IntPtr buffer, ref uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetUserPreferredUILanguages", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLanguages(uint flags, ref uint count, [Out] char[] buffer, ref uint length);
}
