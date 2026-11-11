using System.Text.Json;
using ModelContextProtocol;

namespace Desk.Mcp;

/// <summary>One catalog column as <c>GET /api/meta/columns</c> describes it.</summary>
internal sealed record CatalogColumn(string Name, string Group, string Kind, string Aggregation);

/// <summary>
/// The column catalog and the built-in presets, read from the API once per <c>serve</c> process and kept in memory
/// (ADR-0031 §5). Tools check client-supplied column names against it before a request is sent, for a clean tool
/// error; the API's whitelist stays authoritative. Concurrent first calls share one read.
/// </summary>
internal sealed class DeskCatalog(DeskApiClient api)
{
    /// <summary>The preset a positions tool shows when no columns are named (ADR-0031 §4).</summary>
    public const string DefaultPreset = "Risk";

    private readonly SemaphoreSlim _load = new(1, 1);
    private IReadOnlyDictionary<string, CatalogColumn>? _columns;
    private IReadOnlyDictionary<string, IReadOnlyList<string>>? _presets;

    /// <summary>Every catalog column by name (ordinal, as the API's whitelist matches).</summary>
    public async Task<IReadOnlyDictionary<string, CatalogColumn>> ColumnsAsync(CancellationToken ct) =>
        _columns ?? await LoadAsync(() => _columns, async () =>
        {
            var body = await api.GetJsonAsync("/api/meta/columns", ct);
            return _columns = body.EnumerateArray()
                .Select(c => new CatalogColumn(Text(c, "name"), Text(c, "group"), Text(c, "kind"), Text(c, "aggregation")))
                .ToDictionary(c => c.Name, StringComparer.Ordinal);
        }, ct);

    /// <summary>The columns of the built-in preset <paramref name="name"/> on the positions page.</summary>
    public async Task<IReadOnlyList<string>> PresetAsync(string name, CancellationToken ct)
    {
        var presets = _presets ?? await LoadAsync(() => _presets, async () =>
        {
            var body = await api.GetJsonAsync("/api/presets/positions", ct);
            return _presets = body.EnumerateArray()
                .Where(p => p.TryGetProperty("builtIn", out var b) && b.ValueKind == JsonValueKind.True)
                .ToDictionary(p => Text(p, "name"), p => (IReadOnlyList<string>)
                    [.. p.GetProperty("state").GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)], StringComparer.Ordinal);
        }, ct);
        return presets.TryGetValue(name, out var columns) ? columns : throw new McpException($"The desk API has no built-in preset {name}.");
    }

    /// <summary>
    /// Throws a tool error naming every entry of <paramref name="names"/> the catalog doesn't have, before any request
    /// is sent. <paramref name="what"/> says where they came from ("column", "sort column", "filter column").
    /// </summary>
    public async Task RequireKnownAsync(IEnumerable<string> names, string what, CancellationToken ct)
    {
        var columns = await ColumnsAsync(ct);
        var unknown = names.Where(n => !columns.ContainsKey(n)).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count == 0) return;
        var shown = string.Join(", ", unknown.Take(5).Select(Quote)) + (unknown.Count > 5 ? $" and {unknown.Count - 5} more" : "");
        throw new McpException(Redact.Text($"Unknown {what}{(unknown.Count > 1 ? "s" : "")}: {shown}. Call list_columns for the valid names (restart desk-mcp if the desk was just deployed: it reads the catalog once); nothing was sent."));
    }

    /// <summary>A name as the error shows it: quoted, JSON-escaped and cut at 64 characters, so input can't shape the message.</summary>
    internal static string Quote(string name) => JsonSerializer.Serialize(name.Length > 64 ? name[..64] + "…" : name);

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private async Task<T> LoadAsync<T>(Func<T?> cached, Func<Task<T>> load, CancellationToken ct) where T : class
    {
        await _load.WaitAsync(ct);
        try
        {
            return cached() ?? await load();
        }
        finally
        {
            _load.Release();
        }
    }
}
