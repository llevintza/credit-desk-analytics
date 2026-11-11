using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Desk.Mcp.Tests;

/// <summary>
/// The built <c>desk-mcp</c> as a real child process on stdin/stdout, against the test API on a loopback Kestrel port:
/// stdout carries only the protocol (the client would fail on anything else) and stderr carries no token or email.
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class StdioProcessTests(DeskApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_desk_mcp_process_serves_tools_over_stdio()
    {
        var host = api.Host();
        host.UseKestrel(0);
        host.StartServer();
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .Select(a => new Uri(a)).First(a => a.Scheme == "http");
        var origin = $"http://127.0.0.1:{address.Port}";

        using var home = new ConfigHome();
        var email = await DeskApiFixture.CreateUserAsync(host, DateTimeOffset.UtcNow);
        var login = new DeskMcpApp(TextWriter.Null, new FakePrompt(email, DeskApiFixture.Password), home.Env, TimeProvider.System);
        Assert.Equal(0, await login.RunAsync(["login", "--api", origin], Stream.Null, Stream.Null, Ct));
        var token = home.Store(origin).Read()!.RefreshToken;

        var stderr = new ConcurrentQueue<string>();
        var dll = DeskMcpBuildOutput();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "desk",
            Command = "dotnet",
            Arguments = [dll, "serve", "--api", origin],
            EnvironmentVariables = new Dictionary<string, string?> { ["XDG_CONFIG_HOME"] = home.Path, ["DATABASE_URL"] = null },
            StandardErrorLines = stderr.Enqueue,
        });
        McpClient connected;
        try
        {
            connected = await McpClient.CreateAsync(transport, cancellationToken: Ct);
        }
        catch (ClientTransportClosedException e)
        {
            // The child exited before the handshake: surface what it wrote to stderr, which is otherwise lost.
            throw new InvalidOperationException("desk-mcp exited before the MCP handshake. stderr:\n" + string.Join('\n', stderr), e);
        }
        await using (var client = connected)
        {
            Assert.Equal("desk", client.ServerInfo?.Name);
            var result = await client.CallToolAsync("list_portfolios", new Dictionary<string, object?>(), cancellationToken: Ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.False(result.IsError is true, text);
            Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("rows").GetArrayLength() > 0);
        }

        var output = string.Join('\n', stderr);
        Assert.Contains("serving " + origin, output);
        Assert.DoesNotContain(token, output);
        Assert.DoesNotContain(home.Store(origin).Read()!.RefreshToken, output);
        Assert.DoesNotContain(email, output);
    }

    /// <summary>
    /// desk-mcp's own build output (src/Desk.Mcp/bin/&lt;configuration&gt;/&lt;tfm&gt;), not the copy in this test's bin.
    /// The test bin also serves Desk.Api, so when the ASP.NET Core shared framework is newer than desk-mcp's
    /// Microsoft.Extensions.* packages, the SDK keeps the framework's copy and drops the package DLLs from it.
    /// desk-mcp runs on Microsoft.NETCore.App alone, so from there it can't load Microsoft.Extensions.Hosting
    /// (the CI runner's newer runtime hit this). Its own output always holds its full dependency set, like an install.
    /// </summary>
    private static string DeskMcpBuildOutput()
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var (tfm, configuration) = (bin.Name, bin.Parent!.Name);
        for (var dir = bin; dir is not null; dir = dir.Parent)
        {
            var dll = Path.Combine(dir.FullName, "src", "Desk.Mcp", "bin", configuration, tfm, "Desk.Mcp.dll");
            if (File.Exists(dll)) return dll;
        }
        throw new InvalidOperationException($"src/Desk.Mcp/bin/{configuration}/{tfm}/Desk.Mcp.dll not found above {bin.FullName}: build the solution first.");
    }
}
