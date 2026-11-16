using System.Collections.Frozen;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Desk.Api.Auth;
using Desk.Api.Limits;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §2 (A2): <c>POST /api/analytics/ga</c>. The signed-in SPA, after consent, posts batches of GA events in the
/// Measurement Protocol's own shape (#647's <c>GaBatch</c>); the API adds <c>user_id</c> (the key), the country and the
/// device family and forwards them to the app's own GA4 stream with the API secret, which never leaves the server.
/// <list type="bullet">
/// <item>Signed in only (the <c>/api</c> group's policy): the consent value in the browser is advisory (§3a).</item>
/// <item>One token of the caller's bucket is charged by the <c>/api</c> limiter before the handler runs, so one inbound
/// call is at most one outbound call of at most <see cref="MaxEvents"/> events. No database permit: it never touches the
/// database (<see cref="GaRelayEndpoint"/>).</item>
/// <item>Best effort: a 2 s timeout linked to the request's token, never retried; the answer is 204 whatever Google says.</item>
/// <item>No <c>ip_override</c>, no Google Signals or ads features. With GA off it is a validated no-op.</item>
/// <item>R668-2 (#669): only the param names in <see cref="AllowedParams"/> are forwarded, and no string value with an
/// <c>@</c> or a <c>?</c> (an email, or a URL with a query). Anything else is dropped from the forwarded body, never
/// relayed: the SPA sends route patterns, never ids or free text (ADR-0021 amendment).</item>
/// </list>
/// </summary>
public static partial class GaRelay
{
    public const string Path = "/analytics/ga";
    /// <summary>Google's per-request limit; the SPA sends no more either.</summary>
    public const int MaxEvents = 25;
    public const int MaxParams = 25;
    public const int MaxClientIdLength = 64;
    public const int MaxStringValueLength = 100;
    public const string HttpClientName = "ga-relay";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    internal static readonly Uri Collect = new("https://www.google-analytics.com/mp/collect");

    /// <summary>
    /// The param names #647's SPA sends (<c>GaBatcher</c>, <c>landingAttribution</c>, the page view). <c>track()</c>
    /// sends no event data today; a new field must be added here before GA will see it.
    /// </summary>
    internal static readonly FrozenSet<string> AllowedParams = FrozenSet.ToFrozenSet(
    [
        "page_location", "page_title", "page_referrer",
        "utm_source", "utm_medium", "utm_campaign",
        "session_id", "engagement_time_msec",
    ], StringComparer.Ordinal);

    /// <summary>Whether a validated param may be forwarded: an allowlisted name, and no email- or query-like string.</summary>
    internal static bool Forwardable(string name, JsonElement value) =>
        AllowedParams.Contains(name)
        && (value.ValueKind != JsonValueKind.String || value.GetString()!.AsSpan().IndexOfAny('@', '?') < 0);

    public static RouteGroupBuilder MapGaRelayEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost(Path, RelayAsync)
            .WithMetadata(GaRelayEndpoint.Instance, Limits.NoDatabaseEndpoint.Instance)
            .WithTags("Analytics")
            .WithName("RelayGaEvents")
            .WithSummary("Forwards a consented batch of up to 25 GA events to the app's GA4 property, adding the pseudonymous key, country and device family.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest);
        return api;
    }

    internal static async Task<IResult> RelayAsync(GaBatchRequest body, HttpContext http, AnalyticsOptions options, GaForwarder forwarder, CancellationToken ct)
    {
        if (Validate(body) is { } error)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid GA batch", detail: error);
        if (options.GaEnabled)
            await forwarder.ForwardAsync(http, body, ct);
        return Results.NoContent();
    }

    /// <summary>Null when the batch may be forwarded, else why not. Only names, enumerations and short values pass.</summary>
    internal static string? Validate(GaBatchRequest body)
    {
        if (string.IsNullOrEmpty(body.ClientId) || body.ClientId.Length > MaxClientIdLength || !ClientId().IsMatch(body.ClientId))
            return $"client_id must be 1 to {MaxClientIdLength} letters, digits, dots, dashes or underscores.";
        if (body.Events is not { Length: > 0 and <= MaxEvents } events)
            return $"events must hold 1 to {MaxEvents} events.";
        foreach (var e in events)
        {
            if (e is null || string.IsNullOrEmpty(e.Name) || !Name().IsMatch(e.Name))
                return "Each event name must be a letter followed by up to 39 letters, digits or underscores.";
            if (e.Params is null) continue;
            if (e.Params.Count > MaxParams)
                return $"An event holds at most {MaxParams} params.";
            foreach (var (key, value) in e.Params)
            {
                if (!Name().IsMatch(key))
                    return "Each param name must be a letter followed by up to 39 letters, digits or underscores.";
                var ok = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString()!.Length <= MaxStringValueLength,
                    // A JSON number always reads as a double (1e400 reads as infinity), so only finiteness decides: refused.
                    JsonValueKind.Number => double.IsFinite(value.GetDouble()),
                    _ => false,
                };
                if (!ok)
                    return $"Each param value must be a number or a string of at most {MaxStringValueLength} characters.";
            }
        }
        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex ClientId();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,39}$")]
    private static partial Regex Name();
}

/// <summary>Endpoint metadata: the GA relay holds no database permit and no per-user concurrency slot (it only forwards).</summary>
public sealed class GaRelayEndpoint
{
    public static readonly GaRelayEndpoint Instance = new();
}

/// <summary>#647's <c>GaBatch</c>: <c>{ client_id, events: [{ name, params }] }</c>.</summary>
public sealed record GaBatchRequest(
    [property: JsonPropertyName("client_id")] string? ClientId,
    [property: JsonPropertyName("events")] GaEventRequest?[]? Events);

public sealed record GaEventRequest(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("params")] Dictionary<string, JsonElement>? Params);

/// <summary>
/// The outbound half of the relay: one Measurement Protocol POST per validated batch. Never logs the URL (it carries
/// the API secret), the body or the response; a failure is one warning with its kind only.
/// </summary>
public sealed class GaForwarder(IHttpClientFactory clients, AnalyticsOptions options, AnalyticsKeys keys, CountryLookup countries,
    ClientAddress addresses, TimeProvider time, ILogger<GaForwarder> logger)
{
    public async Task ForwardAsync(HttpContext http, GaBatchRequest batch, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(GaRelay.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var content = new ByteArrayContent(Body(http, batch));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var url = new Uri(GaRelay.Collect, $"?measurement_id={Uri.EscapeDataString(options.GaMeasurementId!)}&api_secret={Uri.EscapeDataString(options.GaApiSecret!)}");
            using var response = await clients.CreateClient(GaRelay.HttpClientName).PostAsync(url, content, linked.Token);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("GA relay: the Measurement Protocol answered {Status}; the batch was dropped.", (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller went away (a page hide): nothing to answer.
        }
        catch (Exception ex)
        {
            // Never the message: it could carry the request URI, and with it the secret.
            logger.LogWarning("GA relay: the batch was dropped ({Error}).", timeout.IsCancellationRequested ? "timeout" : ex.GetType().Name);
        }
    }

    /// <summary>
    /// The Measurement Protocol body: the client's events, with only <see cref="GaRelay.Forwardable"/> params, plus
    /// user_id, user_location and device. No ip_override.
    /// </summary>
    internal byte[] Body(HttpContext http, GaBatchRequest batch)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("client_id", batch.ClientId);
            if (http.User.TryGetAccountId(out var id) && Guid.TryParse(id, out var accountId) && keys.User(accountId) is { } key)
                w.WriteString("user_id", AnalyticsKeys.Hex(key));
            if (countries.Find(addresses.AddressOf(http)) is { } country)
            {
                w.WriteStartObject("user_location");
                w.WriteString("country_id", country);
                w.WriteEndObject();
            }
            var (browser, os) = UserAgentFamily.Split(http.Request.Headers.UserAgent.ToString());
            w.WriteStartObject("device");
            w.WriteString("browser", browser);
            w.WriteString("operating_system", os);
            w.WriteEndObject();
            w.WriteStartArray("events");
            foreach (var e in batch.Events!)
            {
                w.WriteStartObject();
                w.WriteString("name", e!.Name);
                w.WriteStartObject("params");
                foreach (var (name, value) in e.Params ?? [])
                {
                    if (!GaRelay.Forwardable(name, value)) continue; // dropped, never forwarded
                    w.WritePropertyName(name);
                    value.WriteTo(w);
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }
}
