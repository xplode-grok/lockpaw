using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lockpaw;

public sealed class AppSettings
{
    public string Hotkey { get; set; } = "Ctrl+Shift+L";
    public bool StartWithWindows { get; set; }
    public bool RequireAuthentication { get; set; }
    public string Message { get; set; } = "Covered. Your agents keep running.";
    public bool ShowTimer { get; set; } = true;
    public string Glow { get; set; } = "normal";
    public int FadeAfterMinutes { get; set; }
    public bool ShowProjects { get; set; }
    public bool PlaySound { get; set; }
    public string Relay { get; set; } = "off";
    public string NtfyServer { get; set; } = "https://ntfy.sh";
    public string NtfyTopic { get; set; } = "";
    public string WebhookUrl { get; set; } = "";
    public bool RelayProjects { get; set; }
    public bool Welcomed { get; set; }

    public HotkeyChord HotkeyChord => HotkeyChord.ParseOrDefault(Hotkey);

    public GlowIntensity GlowIntensity => GlowStrength.Parse(Glow);

    public RelayProvider RelayProvider => Relay?.Trim().ToLowerInvariant() switch
    {
        "ntfy" => RelayProvider.Ntfy,
        "pushover" => RelayProvider.Pushover,
        "webhook" => RelayProvider.Webhook,
        _ => RelayProvider.Off,
    };
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public static void Save(string path, AppSettings settings)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, JsonSerializer.Serialize(settings, Options) + "\n");
    }
}
