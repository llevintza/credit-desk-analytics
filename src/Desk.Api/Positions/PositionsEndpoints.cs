using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Desk.Api.Audit;
using Desk.Api.Auth;
using Desk.Api.Lab;
using Desk.Api.Limits;
using Desk.Api.Telemetry;
using Desk.Data.Catalog;
using Desk.Data.Grid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;

namespace Desk.Api.Positions;

/// <summary>P1 positions grid (README §6): one block + summary per request, cache-first, and a streamed CSV export.</summary>
public static class PositionsEndpoints
{
    /// <summary>The built-in export cap; <c>EXPORT_MAX_ROWS</c> may only lower it (<see cref="LimitsOptions.ExportMaxRows"/>).</summary>
    public const int MaxExportRows = 25_000;

    /// <summary>Sent as <c>true</c>, before the first byte, when more rows match than the export cap (README §8, #277).</summary>
    public const string TruncatedHeader = "X-Export-Truncated";

    public static RouteGroupBuilder MapPositionsEndpoints(this RouteGroupBuilder api)
    {
        var positions = api.MapGroup("/positions").WithTags("Positions");

        positions.MapPost("/query", QueryAsync)
            .WithName("QueryPositions")
            .WithSummary("One block of the positions grid (columnar) plus the summary over all filtered rows. JSON, or MessagePack on Accept: "
                + $"{ColumnarSerializer.MsgPackContentType}, or row objects on Accept: {ColumnarSerializer.RowJsonContentType} (the Performance Lab's baseline).")
            .Produces(StatusCodes.Status200OK, contentType: ColumnarSerializer.JsonContentType,
                additionalContentTypes: [ColumnarSerializer.MsgPackContentType, ColumnarSerializer.RowJsonContentType])
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        positions.MapPost("/export", ExportAsync)
            .WithMetadata(ExportEndpoint.Instance)
            .WithName("ExportPositions")
            .WithSummary($"Streams the filtered positions as CSV (displayed columns, at most {MaxExportRows:N0} rows, {TruncatedHeader}: true when more match; one export at a time per user, a few in total, under an overall deadline).")
            .Produces(StatusCodes.Status200OK, contentType: "text/csv")
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return api;
    }

    internal static async Task<IResult> QueryAsync(
        GridRequest request, HttpContext http, MetaCache metaCache, IPortfolioEntitlements entitlements,
        GridRepository grid, PositionsCache cache, DatabasePermits permits, TimeProvider time, DeskMetrics metrics, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var meta = await metaCache.GetAsync(ct);
        if (Resolve(request, meta, entitlements, http) is not { } resolved)
            return Unavailable(meta, request);
        if (resolved.Error is not null)
            return resolved.Error;
        var query = resolved.Query!;

        var format = Negotiate(http.Request);
        var contentType = format switch
        {
            Representation.MsgPack => ColumnarSerializer.MsgPackContentType,
            Representation.RowJson => ColumnarSerializer.RowJsonContentType,
            _ => ColumnarSerializer.JsonContentType,
        };
        var hash = Hash(query.CanonicalKey);
        // The ETag changes with the data (reseed), the query and the representation: a 304 needs no database read.
        var tag = format switch { Representation.MsgPack => "mp", Representation.RowJson => "rj", _ => "js" };
        var etag = $"W/\"{query.AsOf:yyyy-MM-dd}:{meta.DataVersion}:{hash}:{tag}\"";
        http.Response.Headers.Vary = HeaderNames.Accept;
        if (CachedResponse.TryHit(http, cache, etag, contentType, started) is { } hit)
        {
            metrics.GridQuery(format, cacheHit: true);
            return hit;
        }
        metrics.GridQuery(format, cacheHit: false);

        // Totals depend on the filter, not on paging or sort: the first block of a view computes them and every later
        // block of that view reads only its indexed page. The first view reads its page and its totals on two
        // connections at once when a spare database permit is free (#241), else in one round trip on one. A lab run
        // with the cache off (admin) computes them again and leaves the cached ones alone.
        var bypass = LabSwitches.BypassCache(http);
        var summaryKey = $"sum:{query.AsOf:yyyy-MM-dd}:{meta.DataVersion}:{Hash(query.SummaryKey)}";
        GridSummary? summary = null;
        if (!bypass)
            cache.Cache.TryGetValue(summaryKey, out summary);
        GridBlock block;
        using (var spare = summary is null ? permits.TryTakeSpare() : null) // released once both connections are back
            block = await grid.ReadBlockAsync(query, meta.Catalog, ct, summary, concurrentSummary: spare?.IsAcquired == true);
        if (summary is null && !bypass)
            cache.Cache.Set(summaryKey, new GridSummary(block.RowCount, block.Summary),
                new MemoryCacheEntryOptions { Size = 256 + 64 * block.Summary.Count, AbsoluteExpiration = meta.ExpiresFor(query.AsOf) });
        var serializeStarted = Stopwatch.GetTimestamp();
        var generatedAt = time.GetUtcNow();
        var bytes = format switch
        {
            Representation.MsgPack => ColumnarSerializer.ToMsgPack(block, query.AsOf, generatedAt),
            Representation.RowJson => ColumnarSerializer.ToRowJson(block, query.AsOf, generatedAt),
            _ => ColumnarSerializer.ToJson(block, query.AsOf, generatedAt),
        };
        var serializeMs = Stopwatch.GetElapsedTime(serializeStarted).TotalMilliseconds;
        return CachedResponse.Store(http, cache, etag, bytes, contentType, meta.ExpiresFor(query.AsOf), block.DbMs, serializeMs, started, block.Rows);
    }

    internal static async Task<IResult> ExportAsync(
        GridRequest request, HttpContext http, MetaCache metaCache, IPortfolioEntitlements entitlements,
        GridRepository grid, ExportGate gate, LimitsOptions limits, ILoggerFactory loggers, DeskMetrics metrics, CancellationToken ct)
    {
        // The rate limiter already refuses this caller; checked again here so the gate is never keyed on a missing
        // id, whichever way the request got in (#361).
        if (!http.User.TryGetAccountId(out var user))
            return PrincipalExtensions.NoAccountId();
        var meta = await metaCache.GetAsync(ct);
        if (Resolve(request, meta, entitlements, http) is not { } resolved)
            return Unavailable(meta, request);
        if (resolved.Error is not null)
            return resolved.Error;
        var query = resolved.Query!;

        // The overall deadline: a slow or stalled reader can't hold the permit and the connection for longer. Armed
        // before a slot is taken, so nothing can throw between taking the slots and the finally that frees them.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.ExportTimeout);

        // One export at a time per user, and a few in total (README §7.2, #127): an export holds a database permit
        // and a connection for the whole stream. Keyed on the account id, so a renamed account's two sessions are one
        // user (#185).
        switch (gate.TryBegin(user))
        {
            case ExportGate.Result.UserBusy:
                metrics.Export(ExportOutcome.UserBusy);
                http.Response.Headers.RetryAfter = "5";
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Export already running",
                    detail: "Wait for your current export to finish.");
            case ExportGate.Result.Full:
                metrics.Export(ExportOutcome.Full);
                http.Response.Headers.RetryAfter = "10";
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many exports",
                    detail: "Other exports are running. Try again shortly.");
        }

        try
        {
            var rows = await WriteCsvAsync(http, grid, query with { Offset = 0, Limit = limits.ExportMaxRows }, meta, deadline.Token);
            if (http.Features.Get<AuditFeature>() is { } audit) audit.Rows = rows;
            metrics.Export(ExportOutcome.Completed);
            return Results.Empty;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            metrics.Export(ExportOutcome.TimedOut);
            loggers.CreateLogger(typeof(PositionsEndpoints)).LogWarning(
                "Export for {User} stopped at its {Seconds} s deadline", http.User.Identity!.Name, limits.ExportTimeout.TotalSeconds);
            if (!http.Response.HasStarted)
            {
                // Not a file any more. No Retry-After: the same export would hit the same deadline.
                http.Response.Headers.Remove(HeaderNames.ContentDisposition);
                http.Response.Headers.Remove(TruncatedHeader);
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Export timed out",
                    detail: "Narrow the filter or the columns and try again.");
            }
            // Part of the file is already sent: break the connection so the download fails instead of ending as a
            // CSV that looks complete.
            http.Abort();
            return Results.Empty;
        }
        finally
        {
            // Also on client cancel: the stream's connection is disposed by the time the exception gets here.
            gate.End(user);
        }
    }

    private static async Task<int> WriteCsvAsync(HttpContext http, GridRepository grid, GridQuery export, MetaSnapshot meta, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        await using var rows = await grid.OpenExportAsync(export, meta.Catalog, ct);
        // Everything the headers say is known before the first byte: the truncation (#130 N5) and the time to the
        // first row (README §8; the CSV is written as it streams, so there is no separate serialize time).
        if (rows.Truncated)
            http.Response.Headers[TruncatedHeader] = "true";
        SetTiming(http, "MISS", rows.DbMs, 0, started);
        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"positions-{export.AsOf:yyyy-MM-dd}.csv\"";
        // Not `await using`: disposing flushes, and a flush must not run after a deadline or a client abort.
        var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(false), bufferSize: 64 * 1024);
        await writer.WriteLineAsync(string.Join(',', export.Columns.Select(c => Csv.Escape(c.Header))).AsMemory(), ct);

        var count = 0;
        var line = new StringBuilder(1024);
        await foreach (var reader in rows.RowsAsync(ct))
        {
            line.Clear();
            for (var i = 0; i < export.Columns.Count; i++)
            {
                if (i > 0) line.Append(',');
                Csv.Append(line, export.Columns[i], reader, i);
            }
            await writer.WriteLineAsync(line, ct);
            count++;
        }
        await writer.FlushAsync(ct);
        return count;
    }

    internal sealed record Resolved(GridQuery? Query, IResult? Error);

    /// <summary>
    /// Validates the as-of date and whitelists the request. Null when there's no data or the date is unknown; an
    /// error result when a filter is too large to apply (dropping it would widen the result).
    /// </summary>
    internal static Resolved? Resolve(GridRequest request, MetaSnapshot meta, IPortfolioEntitlements entitlements, HttpContext http)
    {
        if (!meta.HasData) return null;
        var asOf = request.AsOf ?? meta.AsOfDates[0];
        if (!meta.AsOfDates.Contains(asOf)) return null;
        try
        {
            return new Resolved(meta.Normalizer!.Normalize(request, asOf, entitlements.For(http.User, meta)) with { History = meta.HistoryFor(asOf) }, null);
        }
        catch (GridRequestException e)
        {
            return new Resolved(null, Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Filter can't be applied", detail: e.Message));
        }
    }

    internal static IResult Unavailable(MetaSnapshot meta, GridRequest request) => meta.HasData
        ? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown as-of date",
            detail: $"No positions for {request.AsOf:yyyy-MM-dd}. See GET /api/meta/as-of.")
        : meta.Catalog.Count > 0 && meta.Normalizer is null
            ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Column catalog invalid",
                detail: "The column catalog can't be used; see the server log.")
            : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No data loaded",
                detail: "The database has not been seeded yet.");

    /// <summary>The block's wire format, from <c>Accept</c> (ADR-0007): columnar JSON unless another one is asked for.</summary>
    internal enum Representation { Json, MsgPack, RowJson }

    internal static Representation Negotiate(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();
        if (accept.Contains(ColumnarSerializer.MsgPackContentType, StringComparison.OrdinalIgnoreCase))
            return Representation.MsgPack;
        // Row objects are the Performance Lab's baseline (README §6 P5), never the default.
        return accept.Contains(ColumnarSerializer.RowJsonContentType, StringComparison.OrdinalIgnoreCase)
            ? Representation.RowJson
            : Representation.Json;
    }

    /// <summary>README §8 observability: <c>Server-Timing</c> (db, serialize, total) and <c>X-Cache</c>.</summary>
    internal static void SetTiming(HttpContext http, string cache, double dbMs, double serializeMs, long started)
    {
        http.Response.Headers["X-Cache"] = cache;
        SetServerTiming(http, dbMs, serializeMs, started);
    }

    /// <summary><c>Server-Timing</c> alone, for a response that read no cache (a problem response).</summary>
    internal static void SetServerTiming(HttpContext http, double dbMs, double serializeMs, long started)
    {
        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        http.Response.Headers["Server-Timing"] = string.Create(CultureInfo.InvariantCulture,
            $"db;dur={dbMs:0.0}, ser;dur={serializeMs:0.0}, total;dur={total:0.0}");
    }

    internal static string Hash(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..20];
}

/// <summary>CSV values formatted by catalog kind, in display units (the same precision the grid shows).</summary>
internal static class Csv
{
    /// <summary>
    /// RFC 4180 quoting, plus formula-injection defence: a text cell starting with = + - @ (or tab/CR) would run as
    /// a formula when the file is opened in a spreadsheet, so it gets a leading apostrophe (OWASP CSV injection).
    /// </summary>
    public static string Escape(string s)
    {
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }

    public static void Append(StringBuilder line, ColumnDef col, System.Data.Common.DbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return;
        var inv = CultureInfo.InvariantCulture;
        switch (col.Kind)
        {
            case ColumnKind.Text: line.Append(Escape(r.GetString(i))); break;
            case ColumnKind.Date: line.Append(r.GetFieldValue<DateOnly>(i).ToString("yyyy-MM-dd", inv)); break;
            case ColumnKind.Flag: line.Append(r.GetBoolean(i) ? "true" : "false"); break;
            case ColumnKind.Money: line.Append(r.GetDecimal(i).ToString("0.00", inv)); break;
            case ColumnKind.Key when col.Name == GridQueryNormalizer.RowIdColumn: line.Append(r.GetInt64(i).ToString(inv)); break;
            case ColumnKind.Key or ColumnKind.Count: line.Append(r.GetInt32(i).ToString(inv)); break;
            case ColumnKind.Price: line.Append(r.GetDouble(i).ToString("0.000", inv)); break;
            case ColumnKind.Bp: line.Append(r.GetDouble(i).ToString("0", inv)); break;
            default: line.Append(r.GetDouble(i).ToString("0.00####", inv)); break; // Pct (ratio) and Ratio keep their precision
        }
    }
}
