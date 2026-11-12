using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Audit;
using Desk.Data.Grid;

namespace Desk.Api.Positions;

/// <param name="Wide">The dates with every column (#661); the other dates are older sessions of the daily window, where a
/// column whose <see cref="CatalogColumn.History"/> is "Latest" is unavailable.</param>
public sealed record AsOfResponse(DateOnly Latest, DateOnly[] Dates, DateOnly[] Wide);

/// <param name="History">What an older session of the daily window shows (#661): Daily (its own value), Static (from the
/// latest date) or Latest (unavailable there).</param>
public sealed record CatalogColumn(string Name, string Group, string Kind, string Aggregation, string Header, string History);

public sealed record PortfolioResponse(int PortfolioId, string Name, int FundId, string FundName);

public sealed record PresetResponse(string Name, bool BuiltIn, JsonElement State, DateTimeOffset? UpdatedAt);

public sealed record SavePresetRequest(string? Name, JsonElement State);

/// <summary>README §8 meta endpoints (served from the per-batch <see cref="MetaCache"/>) and per-user column presets.</summary>
public static class MetaEndpoints
{
    public const int MaxPresetStateBytes = 64 * 1024;
    public static readonly IReadOnlySet<string> Pages = new HashSet<string>(StringComparer.Ordinal) { BuiltInPresets.Page };

    public static RouteGroupBuilder MapMetaEndpoints(this RouteGroupBuilder api)
    {
        var meta = api.MapGroup("/meta").WithTags("Meta");
        meta.MapGet("/as-of", AsOfAsync)
            .WithName("GetAsOfDates").WithSummary("Every as-of date, newest first: the wide snapshot's dates and each NYSE session of the trailing daily window.")
            .Produces<AsOfResponse>().ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        meta.MapGet("/columns", ColumnsAsync)
            .WithName("GetColumnCatalog").WithSummary("The column catalog (name, group, kind, aggregation, header, history) that drives the grid.")
            .Produces<CatalogColumn[]>();
        meta.MapGet("/portfolios", PortfoliosAsync)
            .WithName("GetPortfolios").WithSummary("The portfolios the current user is entitled to.")
            .Produces<PortfolioResponse[]>();

        // Server-Timing on every data endpoint (#44, #130 N9-timing). The list is cached per user (ADR-0014) and times
        // itself; a write isn't cached, so its handler's time is the database time.
        var presets = api.MapGroup("/presets").WithTags("Presets");
        presets.MapGet("/{page}", ListPresetsAsync)
            .WithName("ListPresets").WithSummary("Built-in presets plus the current user's saved presets for a page.")
            .Produces<PresetResponse[]>().ProducesProblem(StatusCodes.Status404NotFound);
        presets.MapPut("/{page}", SavePresetAsync)
            .WithName("SavePreset").WithSummary("Creates or replaces one of the current user's presets.")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).AddEndpointFilter(TimedAsync);
        presets.MapDelete("/{page}", DeletePresetAsync)
            .WithName("DeletePreset").WithSummary("Deletes one of the current user's presets (?name=).")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound).AddEndpointFilter(TimedAsync);
        return api;
    }

    /// <summary>Reads the snapshot and reports honestly whether this request loaded it from the database.</summary>
    private static async Task<MetaSnapshot> MetaAsync(HttpContext http, MetaCache cache, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var (meta, loadMs) = await cache.GetWithStatusAsync(ct);
        MarkCache(http, loadMs is null ? "HIT" : "MISS", loadMs ?? 0, started);
        return meta;
    }

    internal static async Task<IResult> AsOfAsync(HttpContext http, MetaCache cache, CancellationToken ct)
    {
        var meta = await MetaAsync(http, cache, ct);
        return meta.AsOfDates.Count == 0
            ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No data loaded")
            : Results.Ok(new AsOfResponse(meta.AsOfDates[0], [.. meta.AsOfDates], [.. meta.WideAsOfDates ?? meta.AsOfDates]));
    }

    internal static async Task<IResult> ColumnsAsync(HttpContext http, MetaCache cache, CancellationToken ct)
    {
        var meta = await MetaAsync(http, cache, ct);
        return Results.Ok(meta.Catalog.Select(c => new CatalogColumn(c.Name, c.Group, c.Kind.ToString(), c.Aggregation.ToString(), c.Header, c.History.ToString())).ToArray());
    }

    internal static async Task<IResult> PortfoliosAsync(HttpContext http, MetaCache cache, IPortfolioEntitlements entitlements, CancellationToken ct)
    {
        var meta = await MetaAsync(http, cache, ct);
        var allowed = entitlements.For(http.User, meta);
        return Results.Ok(meta.UnscopedPortfolios.Where(p => allowed.Contains(p.PortfolioId))
            .Select(p => new PortfolioResponse(p.PortfolioId, p.Name, p.FundId, p.FundName)).ToArray());
    }

    internal static async Task<IResult> ListPresetsAsync(string page, HttpContext http, PresetRepository presets, PresetListCache cache, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (!Pages.Contains(page))
        {
            // No cache was read: no X-Cache, like the other problem responses (#67).
            PositionsEndpoints.SetServerTiming(http, 0, 0, started);
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown page");
        }
        var user = UserId(http.User);
        if (cache.TryGet(user, page, out var cached))
        {
            MarkCache(http, "HIT", 0, started);
            return Results.Bytes(cached!, "application/json");
        }
        var version = cache.Version(user, page); // before the read: a save landing during it must not leave a stale list
        var own = (await presets.ListAsync(user, page, ct))
            .Select(p => new PresetResponse(p.Name, false, JsonElement.Parse(p.State), p.UpdatedAt));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(BuiltIns.Concat(own).ToArray(), DeskJsonContext.Default.PresetResponseArray);
        cache.Store(user, page, bytes, version);
        MarkCache(http, "MISS", Stopwatch.GetElapsedTime(started).TotalMilliseconds, started);
        return Results.Bytes(bytes, "application/json");
    }

    internal static async Task<IResult> SavePresetAsync(string page, SavePresetRequest body, HttpContext http, PresetRepository presets,
        PresetListCache cache, CancellationToken ct)
    {
        if (!Pages.Contains(page)) return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown page");
        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64 || BuiltInPresets.ByName.ContainsKey(name))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid preset name",
                detail: "Use 1-64 characters, not the name of a built-in preset.");
        var state = body.State.ValueKind == JsonValueKind.Object ? body.State.GetRawText() : null;
        // jsonb can't store the NUL character; Postgres would reject the write with a 500.
        if (state is null || state.Length > MaxPresetStateBytes || state.Contains("\\u0000", StringComparison.Ordinal))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid preset state",
                detail: $"State must be a JSON object of at most {MaxPresetStateBytes / 1024} KB, without NUL characters.");

        var saved = await presets.SaveAsync(UserId(http.User), page, name, state, ct);
        cache.Invalidate(UserId(http.User), page);
        return saved switch
        {
            PresetSaveResult.Saved => Results.NoContent(),
            PresetSaveResult.AtLimit => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Too many presets",
                detail: $"Delete one first: at most {PresetRepository.MaxPresetsPerPage} per page."),
            _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Preset changed concurrently", detail: "Try again."),
        };
    }

    internal static async Task<IResult> DeletePresetAsync(string page, string? name, HttpContext http, PresetRepository presets,
        PresetListCache cache, CancellationToken ct)
    {
        if (!Pages.Contains(page) || name is null || !await presets.DeleteAsync(UserId(http.User), page, name, ct))
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such preset");
        cache.Invalidate(UserId(http.User), page);
        return Results.NoContent();
    }

    /// <summary>X-Cache and Server-Timing, and the cache status on the audit row, so Usage counts these reads too.</summary>
    private static void MarkCache(HttpContext http, string cache, double dbMs, long started)
    {
        PositionsEndpoints.SetTiming(http, cache, dbMs, 0, started);
        if (http.Features.Get<AuditFeature>() is { } audit) audit.Cache = cache;
    }

    private static async ValueTask<object?> TimedAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await next(ctx);
        // Presets aren't cached: every response is a MISS, and the handler's time is all database time.
        PositionsEndpoints.SetTiming(ctx.HttpContext, "MISS", Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, started);
        return result;
    }

    /// <summary>The built-in presets never change at runtime: build their responses once.</summary>
    private static readonly PresetResponse[] BuiltIns = BuiltInPresets.ByName
        .Select(p => new PresetResponse(p.Key, true, JsonSerializer.SerializeToElement(new BuiltInState(p.Value), DeskJsonContext.Default.BuiltInState), null))
        .ToArray();

    private static Guid UserId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}

public sealed record BuiltInState(IReadOnlyList<string> Columns);
