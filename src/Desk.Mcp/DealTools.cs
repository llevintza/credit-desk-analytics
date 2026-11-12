using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace Desk.Mcp;

/// <summary>
/// <c>list_deals</c> and <c>get_deal</c> (ADR-0031 §4, #556) over <c>GET /api/deals</c> and <c>GET /api/deals/{id}</c>.
/// Deal, tranche and surveillance terms are desk-wide reference data; holdings are scoped in SQL by the API to the
/// entitled portfolios (ADR-0021's 2026-10-15 amendment). The list endpoint returns every deal, so the filters and the
/// row cap apply here.
/// </summary>
[McpServerToolType]
internal sealed class DealTools(IDeskReader api)
{
    public const string ListPath = "/api/deals";

    public static string DetailPath(int dealId) => $"/api/deals/{dealId.ToString(CultureInfo.InvariantCulture)}";

    // The fields each table shows, as the API names them (DealRow, DealInfo, Tranche, RemitMonth, DealPosition);
    // SharedHelperTests.The_deal_fields_are_every_field_of_the_APIs_record keeps them equal to the API's records.
    public static readonly IReadOnlyList<string> DealFields =
    [
        "dealId", "name", "sector", "subSector", "vintage", "status", "originalBalance", "bondCount", "currentBalance",
        "repBondId", "repClass", "repCusip", "repCurrentBalance", "repCouponType", "repCoupon", "repRating",
        "positions", "heldFace", "heldMarketValue",
    ];

    public static readonly IReadOnlyList<string> InfoFields =
        ["dealId", "name", "sector", "subSector", "vintage", "closingDate", "collateralType", "originalBalance", "currency", "status"];

    public static readonly IReadOnlyList<string> TrancheFields =
    [
        "bondId", "class", "cusip", "seniorityRank", "originalBalance", "currentBalance", "factor", "couponType", "couponOrMargin",
        "couponIndex", "ratingSp", "ratingMoodys", "ratingFitch", "legalFinal", "expectedMaturity",
    ];

    public static readonly IReadOnlyList<string> SurveillanceFields =
        ["period", "loanCount", "dq30", "dq60", "dq90Plus", "cpr", "cdr", "severity", "ocCushion", "icCushion"];

    public static readonly IReadOnlyList<string> PositionFields =
        ["positionId", "portfolioId", "portfolio", "bondId", "class", "face", "marketValue", "price"];

    private const string Holdings =
        "positions, held_face and held_market_value count and sum only the entitled portfolios' positions, across all the deal's bonds; "
        + "they are null when none of those portfolios holds the deal.";

    [McpServerTool(Name = "list_deals", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("Deals for an as-of date. Grain: one row per deal. Deal terms (sector, vintage, status, original balance), bond_count "
        + "and current_balance (summed over the deal's bonds) and the rep_* columns (its representative bond: the most senior, then the "
        + "lowest bond id) are desk-wide reference data, the same for every account. " + Holdings + " held_only: true keeps only the "
        + "deals held, so an account with no portfolios gets zero rows. Rows come in deal_id order; rows_matched counts the deals "
        + "after the filters.")]
    public async Task<string> ListDealsAsync(
        [Description("As-of date, yyyy-MM-dd (get_as_of_dates). Default: the latest.")] string? as_of = null,
        [Description("Portfolio ids whose holdings to show (list_portfolios); ids outside the entitled set are ignored. Default: every entitled portfolio.")]
        int[]? portfolios = null,
        [Description("Keep one sector: CLO, RMBS, CMBS, ABS or CRT (case-insensitive).")] string? sector = null,
        [Description("Keep one deal status, as the status column shows it (case-insensitive).")] string? status = null,
        [Description("Keep only deals the portfolios hold. Default false.")] bool? held_only = null,
        [Description("Rows to return, 1 to 500. Default 100.")] int? limit = null,
        CancellationToken ct = default)
    {
        var date = ToolArgs.AsOf(as_of);
        var rows = ToolArgs.Limit(limit);
        var body = await api.GetJsonAsync(ToolArgs.Path(ListPath, ("asOf", ToolArgs.Date(date)), ("portfolioIds", ToolArgs.Ids(portfolios))), ct);

        var deals = body.GetProperty("deals").EnumerateArray()
            .Where(d => Matches(d, "sector", sector) && Matches(d, "status", status))
            .Where(d => held_only is not true || d.TryGetProperty("positions", out var p) && p.ValueKind == JsonValueKind.Number && p.GetInt32() > 0)
            .ToList();
        var (columns, table) = ToolArgs.Table(deals, DealFields);
        return TableResult.Build(columns, table, rows,
            new JsonObject { ["as_of"] = body.GetProperty("asOf").GetString() });
    }

    [McpServerTool(Name = "get_deal", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("One deal: its terms, its tranches (one row per bond, most senior first: balances, factor, coupon, ratings, maturities), "
        + "12 months of surveillance (one row per monthly remittance of the whole deal: delinquencies, CPR, CDR, severity as fractions; "
        + "OC/IC cushions) and positions (one row per position the entitled portfolios hold in it; none for an account with no portfolios). "
        + "Terms, tranches and surveillance are desk-wide reference data. Each table is capped at limit rows and the result at 64 KB. "
        + "An unknown deal id is \"No such deal\".")]
    public async Task<string> GetDealAsync(
        [Description("The deal id (deal_id in list_deals).")] int deal_id,
        [Description("As-of date, yyyy-MM-dd (get_as_of_dates). Default: the latest.")] string? as_of = null,
        [Description("Portfolio ids whose positions to show (list_portfolios); ids outside the entitled set are ignored. Default: every entitled portfolio.")]
        int[]? portfolios = null,
        [Description("Rows per table, 1 to 500. Default 100.")] int? limit = null,
        CancellationToken ct = default)
    {
        var date = ToolArgs.AsOf(as_of);
        var rows = ToolArgs.Limit(limit);
        var body = await api.GetJsonAsync(ToolArgs.Path(DetailPath(deal_id), ("asOf", ToolArgs.Date(date)), ("portfolioIds", ToolArgs.Ids(portfolios))), ct);

        TableSection Section(string key, IReadOnlyList<string> fields)
        {
            var (columns, table) = ToolArgs.Table(body.GetProperty(key).EnumerateArray(), fields);
            return new TableSection(columns, table, rows);
        }
        return TableResult.BuildSections(
            [Section("tranches", TrancheFields), Section("surveillance", SurveillanceFields), Section("positions", PositionFields)], t => new JsonObject
        {
            ["as_of"] = body.GetProperty("asOf").GetString(),
            ["deal"] = ToolArgs.Object(body.GetProperty("deal"), InfoFields),
            ["tranches"] = t[0],
            ["surveillance"] = t[1],
            ["positions"] = t[2],
        });
    }

    internal static bool Matches(JsonElement deal, string key, string? wanted) =>
        string.IsNullOrWhiteSpace(wanted)
        || deal.TryGetProperty(key, out var v) && string.Equals(v.GetString(), wanted.Trim(), StringComparison.OrdinalIgnoreCase);
}
