using System.Text.RegularExpressions;

namespace Desk.TestSupport;

/// <summary>
/// The Postgres image every Testcontainers database runs: the FROM line of deploy/ci-images/postgres/Dockerfile,
/// the one pin Dependabot bumps. docker-compose.yml, CI and the perf scripts read the same file, so a bump lands
/// everywhere in one PR (ADR-0032). Linked into every test project by tests/Directory.Build.props.
/// </summary>
internal static partial class PostgresImage
{
    private const string PinPath = "deploy/ci-images/postgres/Dockerfile";

    /// <summary><c>postgres:&lt;tag&gt;@sha256:&lt;digest&gt;</c>, read once per test run.</summary>
    public static string Ref { get; } = Read();

    [GeneratedRegex(@"^FROM\s+(postgres:[\w.-]+@sha256:[0-9a-f]{64})\s*$", RegexOptions.Multiline)]
    private static partial Regex FromLine();

    private static string Read()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, PinPath);
            if (!File.Exists(path)) continue;
            var m = FromLine().Match(File.ReadAllText(path));
            return m.Success
                ? m.Groups[1].Value
                : throw new InvalidOperationException($"{path} has no digest-pinned 'FROM postgres:<tag>@sha256:<digest>' line.");
        }
        throw new InvalidOperationException($"{PinPath} not found above {AppContext.BaseDirectory}; run the tests from the repository.");
    }
}
