namespace Desk.Mcp;

/// <summary>
/// The API origin a command talks to (ADR-0031 §2). <c>http://</c> only for the loopback hosts; any other host also
/// needs <c>--live</c> (D17: only Leo points the server at production). No bare name such as the compose service
/// <c>app</c> is exempt (#637, R642-3): it resolves through DNS, so a resolver search domain could send the password to
/// a remote host, and the compose stack serves plain http that only the loopback names reach anyway.
/// </summary>
internal sealed record ApiOrigin(Uri Uri)
{
    private static readonly HashSet<string> Loopback = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    /// <summary>scheme://host[:port], no trailing slash: the key the token file is stored under.</summary>
    public string Value => Uri.GetLeftPart(UriPartial.Authority);

    public override string ToString() => Value;

    public static bool IsLoopback(Uri uri) => Loopback.Contains(uri.Host);

    /// <summary>Parses and checks <paramref name="text"/>; on refusal returns null with a message naming the origin only.</summary>
    public static ApiOrigin? TryParse(string? text, bool live, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = "--api needs an origin such as https://desk.example or http://localhost:8080.";
            return null;
        }
        if (uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "--api takes an origin only (scheme, host and port), with no path, query or user name.";
            return null;
        }
        var origin = new ApiOrigin(uri);
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopback(uri))
        {
            error = $"Refusing {origin}: http:// is allowed only for localhost, 127.0.0.1 and [::1]. Use https://.";
            return null;
        }
        if (!live && !IsLoopback(uri))
        {
            error = $"Refusing {origin}: a host other than localhost, 127.0.0.1 or [::1] also needs --live (ADR-0031 D17).";
            return null;
        }
        return origin;
    }
}
