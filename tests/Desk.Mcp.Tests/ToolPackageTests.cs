using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace Desk.Mcp.Tests;

/// <summary>
/// #637 (R636-2): desk-mcp references Desk.Api for local-DB mode, so the packed tool carries <c>Desk.Api.dll</c>. It must
/// not also carry the API's web root (<c>src/Desk.Api/wwwroot</c>, which holds the SPA's <c>index.html</c>) or its
/// static web assets. This packs the already-built tool, exactly as README §8.1 installs it, and reads the package.
/// </summary>
public sealed class ToolPackageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_packed_tool_carries_no_web_root_or_static_web_assets_and_needs_ASP_NET_Core()
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = bin.Parent!.Name;
        var project = FindProject(bin);
        var output = Directory.CreateTempSubdirectory("desk-mcp-pack-");
        try
        {
            var info = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { "pack", project, "-c", configuration, "--no-build", "-o", output.FullName, "-v", "q", "-nologo" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var pack = Process.Start(info)!;
            var stdout = pack.StandardOutput.ReadToEndAsync(Ct);
            var stderr = pack.StandardError.ReadToEndAsync(Ct);
            try
            {
                // A stuck pack fails this test instead of hanging the suite until the job timeout.
                await pack.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromMinutes(2), Ct);
            }
            catch (TimeoutException)
            {
                pack.Kill(entireProcessTree: true);
                Assert.Fail("dotnet pack did not finish within 2 minutes.");
            }
            Assert.True(pack.ExitCode == 0, $"dotnet pack failed:\n{await stdout}\n{await stderr}");

            var nupkg = Assert.Single(output.GetFiles("Desk.Mcp.*.nupkg"));
            using var zip = ZipFile.OpenRead(nupkg.FullName);
            var entries = zip.Entries.Select(e => e.FullName).ToList();

            Assert.Contains("tools/net10.0/any/Desk.Mcp.dll", entries);
            Assert.Contains("tools/net10.0/any/Desk.Api.dll", entries); // the reason for the check
            Assert.DoesNotContain(entries, e => e.Contains("wwwroot", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.Contains("staticwebassets", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.EndsWith(".html", StringComparison.OrdinalIgnoreCase));

            // README §8.1 (R636-4): the install needs the ASP.NET Core runtime as well as .NET's, in API mode too.
            using var config = JsonDocument.Parse(zip.GetEntry("tools/net10.0/any/Desk.Mcp.runtimeconfig.json")!.Open());
            var frameworks = config.RootElement.GetProperty("runtimeOptions").GetProperty("frameworks").EnumerateArray()
                .Select(f => f.GetProperty("name").GetString()).ToList();
            Assert.Equal(["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"], frameworks);
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static string FindProject(DirectoryInfo bin)
    {
        for (var dir = bin; dir is not null; dir = dir.Parent)
        {
            var csproj = Path.Combine(dir.FullName, "src", "Desk.Mcp", "Desk.Mcp.csproj");
            if (File.Exists(csproj)) return csproj;
        }
        throw new InvalidOperationException($"src/Desk.Mcp/Desk.Mcp.csproj not found above {bin.FullName}.");
    }
}
