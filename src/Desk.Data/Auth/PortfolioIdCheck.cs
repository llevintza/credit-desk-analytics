using Desk.Data.Sources;

namespace Desk.Data.Auth;

/// <summary>
/// Which configured portfolio ids don't exist in <c>core.portfolio</c> (#540, R627-3). <c>app.portfolio_grant</c> has no
/// FK to it (the seeder truncates <c>core</c>), so a mistyped <c>DEMO_PORTFOLIOS</c> id would otherwise be granted
/// silently. An existence check on the admin's own configuration: it returns ids only, never portfolio-owned data, so
/// ADR-0021 scoping doesn't apply. One parameterised query on the Core source.
/// </summary>
public static class PortfolioIdCheck
{
    /// <returns>The ids in <paramref name="ids"/> with no portfolio, ascending; empty when all exist.</returns>
    public static async Task<int[]> UnknownIdsAsync(IDataSourceRegistry sources, IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
            return [];

        await using var conn = await sources.OpenAsync(ConnectionStrings.Core, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT portfolio_id FROM core.portfolio WHERE portfolio_id = ANY(@ids)";
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        var known = new HashSet<int>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                known.Add(reader.GetInt32(0));
        return [.. ids.Where(id => !known.Contains(id)).Distinct().Order()];
    }
}
