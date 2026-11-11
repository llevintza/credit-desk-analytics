using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Desk.Mcp;

/// <summary>One sort key of <c>query_positions</c>.</summary>
internal sealed record PositionSort(
    [property: JsonPropertyName("column"), Description("A catalog column name (list_columns).")] string Column,
    [property: JsonPropertyName("direction"), Description("\"asc\" or \"desc\".")] string Direction = "asc");

/// <summary>One condition of a combined filter: the API's simple filter shape.</summary>
internal sealed record PositionCondition(
    [property: JsonPropertyName("filterType")] string? FilterType = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("filter")] JsonElement? Filter = null,
    [property: JsonPropertyName("filterTo")] JsonElement? FilterTo = null,
    [property: JsonPropertyName("dateFrom")] string? DateFrom = null,
    [property: JsonPropertyName("dateTo")] string? DateTo = null,
    [property: JsonPropertyName("values")] string?[]? Values = null);

/// <summary>
/// One column's filter in the API's filter model (README §6 P1, AG Grid shapes): simple, or combined with
/// <c>operator</c> AND/OR over <c>conditions</c>. Passed to <c>POST /api/positions/query</c> as given; the API parses
/// and parameterizes every value.
/// </summary>
[Description("""
    A column filter (AG Grid filter model). Number: {"filterType":"number","type":"greaterThan","filter":1000000}; types equals,
    notEqual, lessThan, lessThanOrEqual, greaterThan, greaterThanOrEqual, inRange (with filterTo), blank, notBlank.
    Text: {"filterType":"text","type":"contains","filter":"CLO"}; types contains, notContains, equals, notEqual, startsWith,
    endsWith, blank, notBlank. Date: {"filterType":"date","type":"lessThan","dateFrom":"2030-01-01"} (inRange with dateTo).
    Set: {"filterType":"set","values":["AAA","AA"]} (null means blank). Combined: {"filterType":"number","operator":"OR",
    "conditions":[...]}.
    """)]
internal sealed record PositionFilter(
    [property: JsonPropertyName("filterType")] string? FilterType = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("filter")] JsonElement? Filter = null,
    [property: JsonPropertyName("filterTo")] JsonElement? FilterTo = null,
    [property: JsonPropertyName("dateFrom")] string? DateFrom = null,
    [property: JsonPropertyName("dateTo")] string? DateTo = null,
    [property: JsonPropertyName("values")] string?[]? Values = null,
    [property: JsonPropertyName("operator")] string? Operator = null,
    [property: JsonPropertyName("conditions")] PositionCondition[]? Conditions = null);

/// <summary>
/// The position tools (ADR-0031 §4, #555). Both call <c>POST /api/positions/query</c>, so the column-catalog
/// whitelist, parameterized SQL, entitlements (ADR-0021), limits, caching and audit stay in the API. Column, sort and
/// filter names are checked against the catalog first, for a clean error with no request sent.
/// </summary>
[McpServerToolType]
internal sealed class PositionTools(DeskApiClient api, DeskCatalog catalog)
{
    public const string QueryPath = "/api/positions/query";

    /// <summary>The API's sort-key cap (<c>GridQueryNormalizer.MaxSortColumns</c>).</summary>
    public const int MaxSortKeys = 5;

    private const string TotalsNote =
        "totals cover every filtered row, not just the rows returned. They mix aggregations: sums are net (longs and shorts offset), "
        + "while weighted averages (spreads, yields, durations, prices) are weighted by gross |MV| or by face, so they are not sums; "
        + "totals_aggregation names each one (list_columns has the same).";

    [McpServerTool(Name = "query_positions", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("Positions of the entitled portfolios as one columns header plus row arrays (position_id first), with the totals "
        + "over all filtered rows. Defaults: the latest as-of date, every entitled portfolio, the Risk preset's columns, 100 rows. "
        + "Column, sort and filter names must be catalog names (list_columns). The result says truncated: true, with truncated_by "
        + "rows or bytes, when the row limit or the 64 KB cap cut it: ask for fewer columns or a narrower filter. The " + TotalsNote)]
    public async Task<string> QueryPositionsAsync(
        [Description("As-of date, yyyy-MM-dd (get_as_of_dates). Default: the latest.")] string? as_of = null,
        [Description("Portfolio ids to read (list_portfolios); ids outside the entitled set are ignored. Default: every entitled portfolio.")]
        int[]? portfolios = null,
        [Description("Catalog column names (list_columns). Default: the Risk preset.")] string[]? columns = null,
        [Description("Filters keyed by catalog column name, in the API's filter model.")] Dictionary<string, PositionFilter>? filters = null,
        [Description("Sort keys, first one first (at most 5). Ties break on position_id.")] PositionSort[]? sort = null,
        [Description("Rows to return, 1 to 500. Default 100.")] int? limit = null,
        CancellationToken ct = default)
    {
        var rows = limit ?? TableResult.DefaultRows;
        if (rows is < 1 or > TableResult.MaxRows)
            throw new McpException($"limit must be between 1 and {TableResult.MaxRows}.");
        var body = await QueryAsync(as_of, portfolios, columns, filters, sort, rows, ct);
        return await RenderAsync(body, rows, ct);
    }

    [McpServerTool(Name = "get_positions_summary", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("The totals row only, over every position that matches: the same inputs as query_positions without sort and limit, "
        + "and no rows are read. rows_matched is the number of positions in it. The " + TotalsNote)]
    public async Task<string> GetPositionsSummaryAsync(
        [Description("As-of date, yyyy-MM-dd (get_as_of_dates). Default: the latest.")] string? as_of = null,
        [Description("Portfolio ids to total (list_portfolios); ids outside the entitled set are ignored. Default: every entitled portfolio.")]
        int[]? portfolios = null,
        [Description("Catalog column names to total (list_columns); columns without an aggregation have no total. Default: the Risk preset.")]
        string[]? columns = null,
        [Description("Filters keyed by catalog column name, in the API's filter model.")] Dictionary<string, PositionFilter>? filters = null,
        CancellationToken ct = default)
    {
        var body = await QueryAsync(as_of, portfolios, columns, filters, null, 0, ct);
        var o = new JsonObject
        {
            ["as_of"] = body.GetProperty("asOf").GetString(),
            ["rows_matched"] = body.GetProperty("rowCount").GetInt32(),
        };
        foreach (var (key, value) in await TotalsAsync(body, ct)) o[key] = value?.DeepClone();
        return o.ToJsonString();
    }

    /// <summary>Checks every name against the catalog, then sends one query for <paramref name="limit"/> rows (0: the summary only).</summary>
    private async Task<JsonElement> QueryAsync(string? asOf, int[]? portfolios, string[]? columns, Dictionary<string, PositionFilter>? filters,
        PositionSort[]? sort, int limit, CancellationToken ct)
    {
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(asOf))
            date = DateOnly.TryParseExact(asOf.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new McpException("as_of must be a date as yyyy-MM-dd (see get_as_of_dates).");
        // The API keeps the first MaxSortKeys and drops the rest silently (GridQueryNormalizer): refuse instead, as for limit.
        if (sort is { Length: > MaxSortKeys })
            throw new McpException($"sort takes at most {MaxSortKeys} keys; got {sort.Length}.");
        if (sort?.FirstOrDefault(s => s.Direction is not ("asc" or "desc")) is { } bad)
            throw new McpException(Redact.Text($"Sort direction must be \"asc\" or \"desc\" (column {DeskCatalog.Quote(bad.Column)})."));

        var shown = columns is { Length: > 0 } ? columns : await catalog.PresetAsync(DeskCatalog.DefaultPreset, ct);
        await catalog.RequireKnownAsync(shown, "column", ct);
        await catalog.RequireKnownAsync(sort?.Select(s => s.Column) ?? [], "sort column", ct);
        await catalog.RequireKnownAsync(filters?.Keys ?? Enumerable.Empty<string>(), "filter column", ct);

        var request = new JsonObject
        {
            ["asOf"] = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["portfolioIds"] = portfolios is null ? null : new JsonArray([.. portfolios.Select(p => JsonValue.Create(p))]),
            ["startRow"] = 0,
            ["endRow"] = limit,
            ["columns"] = new JsonArray([.. shown.Select(c => JsonValue.Create(c))]),
            ["sortModel"] = new JsonArray([.. (sort ?? []).Select(s => new JsonObject { ["colId"] = s.Column, ["sort"] = s.Direction })]),
            ["filterModel"] = filters is null ? null : JsonSerializer.SerializeToNode(filters),
        };
        return await api.PostJsonAsync(QueryPath, request, ct);
    }

    /// <summary>The API's columnar block (<c>columns</c>, <c>data[col][row]</c>) as row arrays, then the totals.</summary>
    private async Task<string> RenderAsync(JsonElement body, int limit, CancellationToken ct)
    {
        var columns = body.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var rows = Columnar.ToRows(body.GetProperty("data"));
        return TableResult.Build(columns, rows, limit,
            new JsonObject { ["as_of"] = body.GetProperty("asOf").GetString() },
            matched: body.GetProperty("rowCount").GetInt32(),
            after: await TotalsAsync(body, ct));
    }

    private async Task<JsonObject> TotalsAsync(JsonElement body, CancellationToken ct) =>
        Totals(body.GetProperty("summary"), await catalog.ColumnsAsync(ct));

    /// <summary>
    /// <c>totals</c> (the API's summary, column → value) and <c>totals_aggregation</c> (column → catalog aggregation; null
    /// for a column this process's catalog doesn't have yet, after a deploy added it).
    /// </summary>
    internal static JsonObject Totals(JsonElement summary, IReadOnlyDictionary<string, CatalogColumn> known)
    {
        var totals = new JsonObject();
        var aggregation = new JsonObject();
        foreach (var total in summary.EnumerateObject())
        {
            totals[total.Name] = JsonNode.Parse(total.Value.GetRawText());
            aggregation[total.Name] = known.TryGetValue(total.Name, out var c) ? c.Aggregation : null;
        }
        return new JsonObject { ["totals"] = totals, ["totals_aggregation"] = aggregation };
    }
}

/// <summary>Columnar JSON (<c>data[col][row]</c>, ADR-0007) turned into one array per row, values as sent.</summary>
internal static class Columnar
{
    public static List<JsonArray> ToRows(JsonElement data)
    {
        var cols = data.EnumerateArray().Select(c => c.EnumerateArray().ToList()).ToList();
        var count = cols.Count == 0 ? 0 : cols.Max(c => c.Count);
        return [.. Enumerable.Range(0, count).Select(r => new JsonArray([.. cols.Select(c => r < c.Count ? JsonNode.Parse(c[r].GetRawText()) : null)]))];
    }
}
