using System.Diagnostics;
using ModelContextProtocol.Client;

namespace Desk.Mcp.Tests;

/// <summary>
/// ADR-0031 §7: every tool the server offers passes the agent guard. The names come from the running server's
/// <c>tools/list</c>, and each goes through <c>decideMcp</c> in scripts/agents/hooks/lib/mcp.mjs from this checkout,
/// as <c>mcp__desk__&lt;tool&gt;</c> with no arguments, run by node. The position tools also run with every argument set and
/// a filter keyed by each catalog column, and the #556 tools with every argument set, because <c>decideMcp</c> walks nested
/// argument keys (ADR-0031 "Tool names against the guard").
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class ToolNameGuardTests(DeskApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Script = """
        import { pathToFileURL } from "node:url";
        import { resolve } from "node:path";
        const [root, catalog, ...names] = process.argv.slice(1);
        const { decideMcp } = await import(pathToFileURL(resolve(root, "scripts/agents/hooks/lib/mcp.mjs")).href);
        for (const name of names) {
          const d = decideMcp({ tool: `mcp__desk__${name}`, args: {} });
          console.log(`${d.code === 0 ? "allow" : "BLOCK"} mcp__desk__${name}`);
        }
        const cols = catalog.split(",");
        const filters = Object.fromEntries(cols.map((c) => [c, { filterType: "number", type: "inRange", filter: 1, filterTo: 2,
          dateFrom: "2026-01-01", dateTo: "2026-12-31", values: ["a", null], operator: "OR", conditions: [{ filterType: "text", type: "contains", filter: "x" }] }]));
        const args = { as_of: "2026-10-06", portfolios: [1, 2], columns: cols, filters, sort: [{ column: cols[0], direction: "desc" }], limit: 500 };
        for (const name of ["query_positions", "get_positions_summary"]) {
          const d = decideMcp({ tool: `mcp__desk__${name}`, args });
          console.log(`${d.code === 0 ? "allow" : "BLOCK"} mcp__desk__${name} with a filter on each of ${cols.length} catalog columns`);
        }
        const withArgs = {
          get_fund_performance: { fund_id: 1, range: "CUSTOM", from: "2026-01", to: "2026-06" },
          get_insight: { source: "surveillance", grid: "oc_cushion_buckets", as_of: "2026-10-06", portfolios: [1, 2], limit: 500 },
          list_deals: { as_of: "2026-10-06", portfolios: [1, 2], sector: "CLO", status: "Active", held_only: true, limit: 500 },
          get_deal: { deal_id: 1, as_of: "2026-10-06", portfolios: [1, 2], limit: 500 },
        };
        for (const [name, a] of Object.entries(withArgs)) {
          const d = decideMcp({ tool: `mcp__desk__${name}`, args: a });
          console.log(`${d.code === 0 ? "allow" : "BLOCK"} mcp__desk__${name} with every argument set`);
        }
        const control = decideMcp({ tool: "mcp__desk__dispatch_ingest", args: {} });
        console.log(`${control.code === 0 ? "allow" : "BLOCK"} mcp__desk__dispatch_ingest`);
        """;

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CreditDesk.slnx"))) return dir.FullName;
        throw new InvalidOperationException("CreditDesk.slnx not found above the test output");
    }

    [Fact]
    public async Task Every_offered_tool_name_passes_decideMcp()
    {
        using var home = new ConfigHome();
        await using var session = await McpSession.StartAsync(api.Host(), home);
        var names = (await session.Client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).Order().ToList();
        Assert.Equal(10, names.Count);
        var catalog = string.Join(",", Desk.Data.Catalog.ColumnCatalog.PositionSnapshot.Select(c => c.Name));

        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "--input-type=module", "-e", Script, RepoRoot(), catalog }.Concat(names)) start.ArgumentList.Add(arg);
        using var node = Process.Start(start)!;
        var stdout = node.StandardOutput.ReadToEndAsync(Ct);
        var stderr = node.StandardError.ReadToEndAsync(Ct);
        await node.WaitForExitAsync(Ct);
        Assert.True(node.ExitCode == 0, await stderr);

        var lines = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var count = Desk.Data.Catalog.ColumnCatalog.PositionSnapshot.Count;
        Assert.Equal(names.Select(n => $"allow mcp__desk__{n}")
            .Append($"allow mcp__desk__query_positions with a filter on each of {count} catalog columns")
            .Append($"allow mcp__desk__get_positions_summary with a filter on each of {count} catalog columns")
            .Concat(new[] { "get_fund_performance", "get_insight", "list_deals", "get_deal" }.Select(n => $"allow mcp__desk__{n} with every argument set"))
            .Append("BLOCK mcp__desk__dispatch_ingest"), lines);
        TestContext.Current.SendDiagnosticMessage(string.Join(Environment.NewLine, lines));
    }
}
