using System.Text.Json;

namespace OpenSite.Desktop;

/// <summary>Per-user settings: known servers and the certificate each one presented when it was first trusted.</summary>
public sealed class Settings
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSite", "Console");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    public static string BrowserData => Path.Combine(Dir, "WebView2");

    public string LastServer { get; set; } = "";
    public Dictionary<string, string> TrustedCertificates { get; set; } = [];
    /// <summary>Where the window was when it was last closed: left, top, width and height.</summary>
    public int[]? Window { get; set; }
    public bool Maximized { get; set; }
    public double Zoom { get; set; } = 1;

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Accepts "server", "server:port" or an https address. Returns null if it is not valid.</summary>
    public static Uri? Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.Host.Length == 0) return null;
        var hasPort = System.Text.RegularExpressions.Regex.IsMatch(text, @"^https://(\[[^\]]+\]|[^/:]+):\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return new UriBuilder(Uri.UriSchemeHttps, u.Host, hasPort ? u.Port : 8643).Uri;
    }
}
