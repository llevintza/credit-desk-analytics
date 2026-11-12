using System.Text;
using System.Text.Json.Nodes;

namespace Desk.Mcp;

/// <summary>
/// One table of a multi-table result (<see cref="TableResult.BuildSections"/>): <c>extra</c> goes before its header
/// (an id, a title, the grain), and <c>matched</c> is the count the endpoint matched when it paged the rows itself.
/// </summary>
internal sealed record TableSection(IReadOnlyList<string> Columns, IReadOnlyList<JsonArray> Rows, int Limit, JsonObject? Extra = null, int? Matched = null);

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

    /// <summary>
    /// Several tables in one result under one byte cap: each is cut to its own row limit first, then, if the whole is
    /// still over <paramref name="maxBytes"/>, every table is cut to the same largest row count that fits (so a small
    /// table keeps all its rows while a big one gives way). Each table carries its own flags, and the result a top-level
    /// <c>truncated</c>. <paramref name="assemble"/> places the rendered tables (in order) into the result object.
    /// </summary>
    public static string BuildSections(IReadOnlyList<TableSection> sections, Func<IReadOnlyList<JsonObject>, JsonObject> assemble,
        int maxBytes = MaxBytes)
    {
        var takes = sections.Select(s => Math.Min(s.Rows.Count, Math.Clamp(s.Limit, 1, MaxRows))).ToList();
        var most = takes.Count == 0 ? 0 : takes.Max();
        var text = RenderSections(sections, takes, most, assemble);
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;

        int lo = 0, hi = most - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(RenderSections(sections, takes, mid, assemble)) <= maxBytes) lo = mid;
            else hi = mid - 1;
        }
        return RenderSections(sections, takes, lo, assemble);
    }

    private static string RenderSections(IReadOnlyList<TableSection> sections, List<int> takes, int cap,
        Func<IReadOnlyList<JsonObject>, JsonObject> assemble)
    {
        var tables = new List<JsonObject>(sections.Count);
        for (var i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            var total = Math.Max(s.Matched ?? s.Rows.Count, s.Rows.Count);
            var take = Math.Min(takes[i], cap);
            var by = take < takes[i] ? "bytes" : take < total ? "rows" : null;
            tables.Add(Table(s.Columns, s.Rows, take, total, by, s.Extra));
        }
        var o = assemble(tables);
        o["truncated"] = tables.Any(t => t["truncated"]!.GetValue<bool>());
        return o.ToJsonString();
    }

    private static string Render(IReadOnlyList<string> columns, IReadOnlyList<JsonArray> rows, int take, int matched, string? truncatedBy,
        JsonObject? extra, JsonObject? after)
    {
        var o = Table(columns, rows, take, matched, truncatedBy, extra);
        foreach (var (key, value) in after ?? []) o[key] = value?.DeepClone();
        return o.ToJsonString();
    }

    private static JsonObject Table(IReadOnlyList<string> columns, IReadOnlyList<JsonArray> rows, int take, int matched, string? truncatedBy,
        JsonObject? extra)
    {
        var o = new JsonObject();
        foreach (var (key, value) in extra ?? []) o[key] = value?.DeepClone();
        o["columns"] = new JsonArray([.. columns.Select(c => JsonValue.Create(c))]);
        o["rows"] = new JsonArray([.. rows.Take(take).Select(r => r.DeepClone())]);
        o["rows_returned"] = take;
        o["rows_matched"] = matched;
        o["truncated"] = truncatedBy is not null;
        if (truncatedBy is not null) o["truncated_by"] = truncatedBy;
        return o;
    }
}
