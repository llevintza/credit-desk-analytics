using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Desk.Mcp;

/// <summary>
/// <c>get_fund_performance</c> (ADR-0031 §4, #556) over <c>GET /api/funds/{id}/performance</c>. The API gates the fund
/// all-or-nothing (ADR-0021's 2026-10-09 amendment): unless every portfolio of the fund is entitled, it is a 404.
/// </summary>
[McpServerToolType]
internal sealed class FundTools(DeskApiClient api)
{
    public static readonly IReadOnlyList<string> Ranges = ["QTD", "YTD", "1Y", "ITD", "CUSTOM"];

    public static string PerformancePath(int fundId) => $"/api/funds/{fundId.ToString(CultureInfo.InvariantCulture)}/performance";

    [McpServerTool(Name = "get_fund_performance", ReadOnly = true, Idempotent = true, OpenWorld = false, Destructive = false)]
    [Description("A fund's performance by month-end. Grain: one row per month-end for the whole fund (every portfolio of it together, "
        + "not per portfolio): balance is the fund's balance at that month-end; irr is the fund's annualised inception-to-date IRR as "
        + "of that month-end, a fraction (0.0525 = 5.25%), not a sum or an average of monthly returns. The fund is visible only when "
        + "the account is entitled to every one of its portfolios; otherwise, as for an unknown id, the answer is \"No such fund\". "
        + "Fund ids are the fund_id column of list_portfolios. A range outside the fund's data gives zero rows.")]
    public async Task<string> GetFundPerformanceAsync(
        [Description("The fund id (fund_id in list_portfolios).")] int fund_id,
        [Description("QTD, YTD, 1Y, ITD or CUSTOM. Default YTD, or CUSTOM when from or to is given.")] string? range = null,
        [Description("CUSTOM only: the first month, yyyy-MM (or a date in it, yyyy-MM-dd).")] string? from = null,
        [Description("CUSTOM only: the last month, yyyy-MM (or a date in it, yyyy-MM-dd).")] string? to = null,
        CancellationToken ct = default)
    {
        var hasSpan = !string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to);
        var kind = string.IsNullOrWhiteSpace(range) ? (hasSpan ? "CUSTOM" : "YTD") : range.Trim().ToUpperInvariant();
        if (!Ranges.Contains(kind))
            throw new McpException($"range must be one of {string.Join(", ", Ranges)}.");
        DateOnly? first = null, last = null;
        if (kind == "CUSTOM")
        {
            var (f, l) = (Month(from, "from"), Month(to, "to"));
            if (f > l) throw new McpException("from must not be after to.");
            (first, last) = (f, l);
        }
        else if (hasSpan)
        {
            throw new McpException($"from and to go with range CUSTOM, not {kind}.");
        }

        var body = await api.GetJsonAsync(ToolArgs.Path(PerformancePath(fund_id),
            ("range", kind), ("from", ToolArgs.Date(first)), ("to", ToolArgs.Date(last))), ct);

        // The API's pivot: months[] and one row per measure with a value per month. Turned back into one row per month.
        var measures = body.GetProperty("rows").EnumerateArray().ToList();
        var months = body.GetProperty("months").EnumerateArray().ToList();
        var formats = new JsonObject();
        foreach (var m in measures) formats[Key(m.GetProperty("label").GetString()!)] = m.GetProperty("format").GetString();
        var rows = months.Select((month, i) => new JsonArray([
            JsonValue.Create(month.GetString()),
            .. measures.Select(m => JsonNode.Parse(m.GetProperty("values")[i].GetRawText())),
        ])).ToList();
        return TableResult.Build(["month_end", .. measures.Select(m => Key(m.GetProperty("label").GetString()!))], rows, TableResult.MaxRows,
            new JsonObject
            {
                ["fund_id"] = body.GetProperty("fundId").GetInt32(),
                ["fund_name"] = body.GetProperty("fundName").GetString(),
                ["range"] = body.GetProperty("range").GetString(),
                ["from"] = JsonNode.Parse(body.GetProperty("from").GetRawText()),
                ["to"] = JsonNode.Parse(body.GetProperty("to").GetRawText()),
                ["formats"] = formats,
            });
    }

    /// <summary>yyyy-MM (the month's first day) or yyyy-MM-dd; the API resolves either to its month-end.</summary>
    private static DateOnly Month(string? text, string name)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) throw new McpException($"range CUSTOM needs both from and to (missing {name}).");
        if (DateOnly.TryParseExact(t, ["yyyy-MM", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        throw new McpException($"{name} must be a month as yyyy-MM (or a date as yyyy-MM-dd).");
    }

    /// <summary>A measure label as a column name: "Balance" → balance, "IRR" → irr.</summary>
    internal static string Key(string label) =>
        string.Concat(label.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
}
