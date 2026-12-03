namespace Desk.Api.Hardening;

/// <summary>
/// Security headers on every response (README §7.3, ADR-0005).
/// <list type="bullet">
/// <item>No inline or remote scripts anywhere.</item>
/// <item><c>style-src 'unsafe-inline'</c> is needed by Angular's runtime component styles and AG Grid's
/// positioning <c>style</c> attributes; styles can't run code.</item>
/// <item>Swagger UI (admin only) also needs <c>data:</c> images for its icons, so <c>/swagger</c> gets its own policy.</item>
/// <item><c>connect-src</c> names Umami's collection API, for the SPA's own sender (ADR-0034 §3, #647), and, when
/// <c>RUM_COLLECTOR_URL</c> is set, that collector's origin for the SPA's RUM (#697). No Umami, Google or Faro script:
/// <c>script-src</c> stays <c>'self'</c>.</item>
/// </list>
/// </summary>
public sealed class SecurityHeaders(RequestDelegate next, IConfiguration config)
{
    /// <summary>The app's policy with no RUM collector configured.</summary>
    public const string AppCsp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self' " + UmamiCollector + "; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>Umami's collection API origin (ADR-0034 A1), the one fixed cross-origin <c>connect-src</c> host.</summary>
    public const string UmamiCollector = "https://gateway.umami.is";

    /// <summary>
    /// The RUM collector endpoint (#697). The same Render variable is passed to the Docker build, where it becomes the
    /// SPA's <c>DESK_RUM_COLLECTOR_URL</c>; here only its origin is used. Unset: the policy is <see cref="AppCsp"/>.
    /// </summary>
    public const string RumCollectorKey = "RUM_COLLECTOR_URL";

    public const string SwaggerCsp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public const string PermissionsPolicy =
        "accelerometer=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";

    /// <summary>HSTS lifetime (#66). No includeSubDomains or preload: the host is a subdomain of a shared platform domain.</summary>
    public static readonly TimeSpan HstsMaxAge = TimeSpan.FromDays(365);

    private readonly string appCsp = AppCspFor(CollectorOrigin(config[RumCollectorKey]));

    /// <summary>
    /// The collector's origin (<c>https://host[:port]</c>, lower case), or null when the value is unset or not usable:
    /// https only, or http on a loopback host (a local stack's fake collector), with no credentials. Only the scheme,
    /// host and port reach the header, so nothing in the value can add a directive.
    /// </summary>
    public static string? CollectorOrigin(string? raw)
    {
        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0)
            return null;
        var secure = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
        return secure ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() : null;
    }

    /// <summary><see cref="AppCsp"/> with the collector origin added to <c>connect-src</c>, when there is one.</summary>
    public static string AppCspFor(string? collectorOrigin) =>
        collectorOrigin is null
            ? AppCsp
            : AppCsp.Replace("connect-src 'self' " + UmamiCollector + ";", "connect-src 'self' " + UmamiCollector + " " + collectorOrigin + ";", StringComparison.Ordinal);

    public Task InvokeAsync(HttpContext http)
    {
        var h = http.Response.Headers;
        h.ContentSecurityPolicy = http.Request.Path.StartsWithSegments("/swagger") ? SwaggerCsp : appCsp;
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "same-origin";
        h["Permissions-Policy"] = PermissionsPolicy;
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        return next(http);
    }
}
