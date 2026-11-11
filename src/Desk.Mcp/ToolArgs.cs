using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace Desk.Mcp;

/// <summary>Argument checks and request-building shared by the tools, so each refuses bad input the same way, before any request.</summary>
internal static class ToolArgs
{
    /// <summary>A blank <paramref name="asOf"/> is null (the API's latest date); anything else must be yyyy-MM-dd.</summary>
    public static DateOnly? AsOf(string? asOf) =>
        string.IsNullOrWhiteSpace(asOf)
            ? null
            : DateOnly.TryParseExact(asOf.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new McpException("as_of must be a date as yyyy-MM-dd (see get_as_of_dates).");

    /// <summary>The row limit: <see cref="TableResult.DefaultRows"/> when not given, refused outside 1 to <see cref="TableResult.MaxRows"/>.</summary>
    public static int Limit(int? limit)
    {
        var rows = limit ?? TableResult.DefaultRows;
        return rows is < 1 or > TableResult.MaxRows ? throw new McpException($"limit must be between 1 and {TableResult.MaxRows}.") : rows;
    }

    /// <summary>
    /// <paramref name="path"/> with a query string of the pairs that have a value, each escaped. Portfolio ids go as the
    /// API's comma-separated <c>portfolioIds</c>; none (or an empty list) means every entitled portfolio.
    /// </summary>
    public static string Path(string path, params (string Key, string? Value)[] query)
    {
        var sb = new StringBuilder(path);
        var first = true;
        foreach (var (key, value) in query)
        {
            if (string.IsNullOrEmpty(value)) continue;
            sb.Append(first ? '?' : '&').Append(key).Append('=').Append(Uri.EscapeDataString(value));
            first = false;
        }
        return sb.ToString();
    }

    public static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? Ids(int[]? ids) => ids is { Length: > 0 } ? string.Join(',', ids.Select(i => i.ToString(CultureInfo.InvariantCulture))) : null;

    /// <summary>camelCase (the API's JSON) → snake_case (the tools' output): <c>heldMarketValue</c> → <c>held_market_value</c>.</summary>
    public static string Snake(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        foreach (var c in name)
        {
            if (char.IsUpper(c))
            {
                if (sb.Length > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The values of <paramref name="keys"/> in <paramref name="item"/>, as sent; null for a missing key.</summary>
    public static JsonArray Row(JsonElement item, IEnumerable<string> keys) =>
        new([.. keys.Select(k => item.TryGetProperty(k, out var v) ? JsonNode.Parse(v.GetRawText()) : null)]);

    /// <summary>
    /// An array of API objects as one snake_case header plus row arrays, the fields <paramref name="keys"/> (camelCase, as
    /// the API sends them) in that order. The list is explicit, so the header stands with zero rows and a field the API
    /// adds later leaves the server only once a release names it.
    /// </summary>
    public static (List<string> Columns, List<JsonArray> Rows) Table(IEnumerable<JsonElement> items, IReadOnlyList<string> keys) =>
        ([.. keys.Select(Snake)], [.. items.Select(i => Row(i, keys))]);

    /// <summary>The fields <paramref name="keys"/> of one API object, with snake_case keys and values as sent.</summary>
    public static JsonObject Object(JsonElement item, IReadOnlyList<string> keys)
    {
        var o = new JsonObject();
        foreach (var k in keys) o[Snake(k)] = item.TryGetProperty(k, out var v) ? JsonNode.Parse(v.GetRawText()) : null;
        return o;
    }
}
