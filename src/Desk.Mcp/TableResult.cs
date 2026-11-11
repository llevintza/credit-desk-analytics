using System.Text;
using System.Text.Json.Nodes;

namespace Desk.Mcp;

/// <summary>
/// A tool result as one <c>columns</c> header plus row arrays (ADR-0031 §5), capped at <see cref="MaxRows"/> rows and
/// <see cref="MaxBytes"/> bytes of UTF-8. A cut is flagged with <c>truncated</c>, <c>truncated_by</c>,
/// <c>rows_returned</c> and <c>rows_matched</c>. <c>extra</c> goes before the table and <c>after</c> after it (a totals row,
/// say); both count against the byte cap. When the endpoint already paged the rows, pass the count it matched as
/// <c>matched</c>: the row flag then compares against that, not against the rows received.
/// </summary>
internal static class TableResult
{
    public const int DefaultRows = 100;
    public const int MaxRows = 500;
    public const int MaxBytes = 65_536;

    public static string Build(IReadOnlyList<string> columns, IReadOnlyList<JsonArray> rows, int limit, JsonObject? extra = null,
        int maxBytes = MaxBytes, int? matched = null, JsonObject? after = null)
    {
        var total = Math.Max(matched ?? rows.Count, rows.Count);
        var take = Math.Min(rows.Count, Math.Clamp(limit, 1, MaxRows));
        var by = take < total ? "rows" : null;
        var text = Render(columns, rows, take, total, by, extra, after);
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;

        // The most rows that fit: Render grows with the row count, so search it.
        int lo = 0, hi = take - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(Render(columns, rows, mid, total, "bytes", extra, after)) <= maxBytes) lo = mid;
            else hi = mid - 1;
        }
        return Render(columns, rows, lo, total, "bytes", extra, after);
    }

    private static string Render(IReadOnlyList<string> columns, IReadOnlyList<JsonArray> rows, int take, int matched, string? truncatedBy,
        JsonObject? extra, JsonObject? after)
    {
        var o = new JsonObject();
        foreach (var (key, value) in extra ?? []) o[key] = value?.DeepClone();
        o["columns"] = new JsonArray([.. columns.Select(c => JsonValue.Create(c))]);
        o["rows"] = new JsonArray([.. rows.Take(take).Select(r => r.DeepClone())]);
        o["rows_returned"] = take;
        o["rows_matched"] = matched;
        o["truncated"] = truncatedBy is not null;
        if (truncatedBy is not null) o["truncated_by"] = truncatedBy;
        foreach (var (key, value) in after ?? []) o[key] = value?.DeepClone();
        return o.ToJsonString();
    }
}
