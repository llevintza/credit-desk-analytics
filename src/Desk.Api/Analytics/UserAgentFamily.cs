namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §4: the browser and OS family of a user agent (<c>Chrome/macOS</c>, <c>Firefox/Linux</c>, <c>Other/Other</c>),
/// from a small fixed table. Never the full string, never a version: the result is one of a closed set of values.
/// </summary>
public static class UserAgentFamily
{
    public const string Other = "Other";

    // First match wins: Edge and Opera also say "Chrome", Chrome also says "Safari", Android also says "Linux",
    // iPadOS can say "Macintosh".
    private static readonly (string Token, string Family)[] Browsers =
    [
        ("Edg/", "Edge"), ("EdgA/", "Edge"), ("EdgiOS/", "Edge"),
        ("OPR/", "Opera"), ("SamsungBrowser/", "Samsung"),
        ("Firefox/", "Firefox"), ("FxiOS/", "Firefox"),
        ("Chrome/", "Chrome"), ("CriOS/", "Chrome"), ("Chromium/", "Chrome"),
        ("Safari/", "Safari"),
    ];

    private static readonly (string Token, string Family)[] Systems =
    [
        ("iPhone", "iOS"), ("iPad", "iOS"), ("iPod", "iOS"),
        ("Android", "Android"),
        ("Windows", "Windows"),
        ("CrOS", "ChromeOS"),
        ("Macintosh", "macOS"), ("Mac OS X", "macOS"),
        ("Linux", "Linux"),
    ];

    /// <summary>Browser/OS family; <c>Other/Other</c> for an empty or unknown agent.</summary>
    public static string Parse(string? userAgent)
    {
        var (browser, os) = Split(userAgent);
        return $"{browser}/{os}";
    }

    /// <summary>The two halves, for GA's <c>device.browser</c> and <c>device.operating_system</c>.</summary>
    public static (string Browser, string OperatingSystem) Split(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return (Other, Other);
        return (Find(Browsers, userAgent), Find(Systems, userAgent));
    }

    private static string Find((string Token, string Family)[] table, string userAgent)
    {
        foreach (var (token, family) in table)
            if (userAgent.Contains(token, StringComparison.Ordinal))
                return family;
        return Other;
    }
}
