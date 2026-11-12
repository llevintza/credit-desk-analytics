using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Desk.Mcp;

/// <summary>One P3 insight grid as the tools describe it: its id, title and the aggregation grain of its values.</summary>
internal sealed record InsightGridInfo(string Source, string Id, string Title, string Grain);

/// <summary>
/// <c>list_insight_sources</c> and <c>get_insight</c> (ADR-0031 §4, #556) over <c>GET /api/insights/{source}</c>. Every
/// grid is scoped in SQL by the API to the entitled portfolios (ADR-0021), so an empty scope is zero rows everywhere.
/// The grids and their grains are fixed here, so <c>list_insight_sources</c> sends no request;
/// <c>SharedHelperTests.The_insight_grids_match_the_APIs_catalog_in_order</c> keeps them equal to the API's
/// <c>InsightCatalog</c>. Calls are one at a time (<see cref="RequestGate"/>), well inside the
/// API's 5-in-flight insights partition.
/// </summary>
[McpServerToolType]
internal sealed class InsightTools(IDeskReader api)
{
    /// <summary>
    /// The sources and grids are compiled in (A-633-2): a desk-mcp older than the API refuses a newer grid here, before
    /// any request. That fails closed; the hint says how to get the new grid.
    /// </summary>
    internal const string UpdateHint = "If the desk added it after this desk-mcp build, update desk-mcp (README §8.1).";

    private const string Book = "the entitled portfolios' positions on the as-of date";

    /// <summary>The five sources in the API's order, and what each one's grids read.</summary>
    public static readonly IReadOnlyList<(string Source, string Reads)> Sources =
    [
        ("core", "Position aggregates of " + Book + "."),
        ("market", "Market index and curve levels (not position-weighted), shown only for the sector × rating cells or the book the scope holds."),
        ("surveillance", "Each held deal's latest remittance on or before the as-of date; a deal counts once however many positions hold it."),
        ("pricing", "Marks on the as-of date for the bonds held; a bond counts once however many positions hold it, vendor marks averaged per bond first."),
        ("reference", "Position MV of " + Book + " grouped by counterparty or rating reference data."),
    ];

    public static readonly IReadOnlyList<InsightGridInfo> Grids =
    [
        new("core", "mv_sector_rating", "Market value by sector × rating",
            "Sum of position market value (net) per sector × composite-rating bucket (AAA, AA, A, BBB, BB, ≤B/NR)."),
        new("core", "dv01_sector_duration", "DV01 by sector × effective duration (yrs)",
            "Sum of position DV01 per sector × effective-duration bucket in years."),
        new("core", "pnl_attribution_portfolio", "MTD P&L attribution by portfolio",
            "Sum of positions' month-to-date P&L by component (carry, roll-down, rates, spread, idiosyncratic, total), one row per portfolio."),
        new("core", "top_issuers_mv", "Top 5 issuers by market value",
            "Top 5 issuers by summed position MV; % of book is that MV's share of the scope's total MV; Positions counts positions."),
        new("core", "vintage_concentration", "Concentration by vintage",
            "Summed position MV, its share of the scope's total MV and the position count per deal-vintage bucket."),
        new("core", "watchlist_sector", "Watchlist by sector",
            "Per sector: distinct deals held; their original balance summed once per deal (not per position); count and summed MV of "
            + "watchlist positions; watchlist MV as a share of the sector's MV."),
        new("market", "spread_change_1m", "Spread change 1M (bp) by sector × rating",
            "Index spread change over about one month, in bp, per sector × rating cell the scope holds. Index levels, not position-weighted."),
        new("market", "curve_moves", "Curve moves (level, change in bp)",
            "UST and SOFR curve levels (fractions) and 1W/1M changes (bp) at 3M, 2Y, 5Y, 10Y and 30Y. Market data, shown when the scope holds any position."),
        new("market", "spread_percentile_2y", "Spread percentile vs 2Y by sector × rating",
            "Where today's index spread sits in its own 2-year history (0 to 1), per sector × rating cell the scope holds. Not position-weighted."),
        new("surveillance", "dq60_sector_vintage", "60+ day delinquency by sector × vintage (loan-weighted)",
            "60+ day delinquency from each held deal's latest remittance, averaged across deals weighted by loan count, per sector × vintage bucket."),
        new("surveillance", "cpr_cdr_servicer", "CPR / CDR by servicer (top 5 by deals held)",
            "Per servicer (top 5 by count of held deals): CPR, CDR and severity from each held deal's latest remittance, loan-count-weighted across deals."),
        new("surveillance", "oc_cushion_buckets", "CLO OC test cushion",
            "Held CLO deals bucketed by their latest OC cushion: Deals counts deals; Held MV sums the scope's position MV in them."),
        new("surveillance", "warf_clo_vintage", "CLO WARF by vintage",
            "Per CLO vintage: count of held deals, and simple (unweighted) averages across those deals of the latest WARF, OC and IC cushions."),
        new("surveillance", "ltv_fico_bands", "Residential deals by LTV × FICO band",
            "Count of held RMBS and CRT deals per latest LTV band × FICO band."),
        new("pricing", "vendor_dispersion", "Vendor price dispersion (max − min, pts)",
            "Held bonds bucketed by the range of vendor prices (max − min, points): Bonds counts bonds; Held MV sums the scope's position MV in them."),
        new("pricing", "internal_vs_vendor", "Internal vs vendor mark by sector (pts)",
            "Per sector: held bonds, and simple averages across bonds of internal mark − average vendor mark and of its absolute value, in points; "
            + "> 1 pt counts bonds off by more than a point."),
        new("pricing", "challenged_marks", "Challenged marks by sector",
            "Per sector: held bonds, how many have a challenged internal mark, that share of bonds, and the summed position MV in challenged bonds."),
        new("reference", "servicer_exposure", "Servicer exposure (top 5 by MV)",
            "Top 5 servicers by summed position MV, that MV's share of the scope's total, and the count of distinct deals held."),
        new("reference", "trustee_exposure", "Trustee exposure (top 5 by MV)",
            "Top 5 trustees by summed position MV, that MV's share of the scope's total, and the count of distinct deals held."),
        new("reference", "rating_agency_split", "MV by rating, per agency",
            "Summed position MV per rating for each agency, every agency's rating mapped onto the S&P scale (NR when unrated)."),
    ];

    public static string Path(string source) => $"/api/insights/{source}";

    [McpServerTool(Name = "list_insight_sources", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("The insight sources and their grids, with the aggregation grain of each grid (what one value sums, counts or "
        + "averages, and over what). Sends no request. Read a source's grids with get_insight.")]
    public string ListInsightSources()
    {
        var rows = Grids.Select(g => new JsonArray(g.Source, g.Id, g.Title, g.Grain)).ToList();
        return TableResult.Build(["source", "grid", "title", "grain"], rows, TableResult.MaxRows, new JsonObject
        {
            ["sources"] = new JsonObject([.. Sources.Select(s => KeyValuePair.Create(s.Source, (JsonNode?)JsonValue.Create(s.Reads)))]),
        });
    }

    [McpServerTool(Name = "get_insight", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("One insight source's small grids (or one grid of it) for an as-of date, each as a columns header plus row arrays "
        + "with its own grain and display formats. Every value is computed only over the entitled portfolios' positions (an empty "
        + "scope gives zero rows). Sources: core, market, surveillance, pricing, reference; list_insight_sources gives every grid's grain. "
        + "Each grid is capped at limit rows, and the whole result at 64 KB: a cut grid says truncated: true with truncated_by.")]
    public async Task<string> GetInsightAsync(
        [Description("core, market, surveillance, pricing or reference.")] string source,
        [Description("One grid id of that source (list_insight_sources). Default: every grid of the source.")] string? grid = null,
        [Description("As-of date, yyyy-MM-dd (get_as_of_dates). Default: the latest.")] string? as_of = null,
        [Description("Portfolio ids to read (list_portfolios); ids outside the entitled set are ignored. Default: every entitled portfolio.")]
        int[]? portfolios = null,
        [Description("Rows per grid, 1 to 500. Default 100.")] int? limit = null,
        CancellationToken ct = default)
    {
        var name = source?.Trim().ToLowerInvariant() ?? "";
        if (!Sources.Any(s => s.Source == name))
            throw new McpException(Redact.Text($"Unknown source {DeskCatalog.Quote(source ?? "")}. Use one of: {string.Join(", ", Sources.Select(s => s.Source))}. "
                + UpdateHint));
        var id = string.IsNullOrWhiteSpace(grid) ? null : grid.Trim();
        if (id is not null && !Grids.Any(g => g.Source == name && g.Id == id))
            throw new McpException(Redact.Text($"Source {name} has no grid {DeskCatalog.Quote(id)}. Its grids: "
                + $"{string.Join(", ", Grids.Where(g => g.Source == name).Select(g => g.Id))}. " + UpdateHint));
        var date = ToolArgs.AsOf(as_of);
        var rows = ToolArgs.Limit(limit);

        var body = await api.GetJsonAsync(ToolArgs.Path(Path(name),
            ("asOf", ToolArgs.Date(date)), ("portfolioIds", ToolArgs.Ids(portfolios)), ("grid", id)), ct);
        var sections = body.GetProperty("grids").EnumerateArray().Select(g => Section(name, g, rows)).ToList();
        return TableResult.BuildSections(sections, tables => new JsonObject
        {
            ["source"] = body.GetProperty("source").GetString(),
            ["as_of"] = body.GetProperty("asOf").GetString(),
            ["grids"] = new JsonArray([.. tables]),
        });
    }

    internal static TableSection Section(string source, JsonElement grid, int limit)
    {
        var id = grid.GetProperty("id").GetString()!;
        var columns = grid.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var rows = grid.GetProperty("rows").EnumerateArray().Select(r => (JsonArray)JsonNode.Parse(r.GetRawText())!).ToList();
        return new TableSection(columns, rows, limit, new JsonObject
        {
            ["id"] = id,
            ["title"] = grid.GetProperty("title").GetString(),
            // A grid the API added after this release has no grain here yet: say so rather than guess.
            ["grain"] = Grids.FirstOrDefault(g => g.Source == source && g.Id == id)?.Grain ?? "Not described by this desk-mcp version.",
            ["formats"] = JsonNode.Parse(grid.GetProperty("format").GetRawText()),
        });
    }
}
