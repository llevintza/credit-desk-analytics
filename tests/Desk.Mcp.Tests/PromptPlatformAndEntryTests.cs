using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Desk.Mcp.Tests;

/// <summary>The terminal prompt for <c>desk-mcp login</c>: email echoed, password never echoed, Backspace edits.</summary>
public sealed class ConsolePromptTests
{
    private static ConsoleKeyInfo Key(char c, ConsoleKey key) => new(c, key, shift: false, alt: false, control: false);

    private static Func<ConsoleKeyInfo> Keys(params ConsoleKeyInfo[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys);
        return queue.Dequeue;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Interactive_means_input_is_not_redirected(bool redirected, bool interactive) =>
        Assert.Equal(interactive, new ConsolePrompt(() => redirected, TextReader.Null, TextWriter.Null, Keys()).Interactive);

    [Fact]
    public void The_default_prompt_reads_the_real_console_redirection() =>
        Assert.Equal(!Console.IsInputRedirected, new ConsolePrompt().Interactive);

    [Fact]
    public void ReadLine_prompts_on_stderr_and_reads_one_line()
    {
        var error = new StringWriter();
        var prompt = new ConsolePrompt(() => false, new StringReader("analyst@desk.example\nnext"), error, Keys());
        Assert.Equal("analyst@desk.example", prompt.ReadLine("Email: "));
        Assert.Equal("Email: ", error.ToString());
    }

    [Fact]
    public void ReadLine_at_end_of_input_is_empty() =>
        Assert.Equal("", new ConsolePrompt(() => false, TextReader.Null, TextWriter.Null, Keys()).ReadLine("Email: "));

    [Fact]
    public void ReadSecret_edits_with_Backspace_ignores_control_keys_and_never_echoes()
    {
        var error = new StringWriter();
        var prompt = new ConsolePrompt(() => false, TextReader.Null, error, Keys(
            Key('\b', ConsoleKey.Backspace), // nothing to delete yet
            Key('s', ConsoleKey.S),
            Key('x', ConsoleKey.X),
            Key('\b', ConsoleKey.Backspace),
            Key('\t', ConsoleKey.Tab), // a control character, dropped
            Key('3', ConsoleKey.D3),
            Key('\r', ConsoleKey.Enter),
            Key('z', ConsoleKey.Z))); // after Enter: never read
        Assert.Equal("s3", prompt.ReadSecret("Password: "));
        Assert.Equal("Password: " + Environment.NewLine, error.ToString());
    }
}

/// <summary>The Windows rules of the token store (%APPDATA%, no Unix modes), exercised on any OS through the platform flag.</summary>
public sealed class TokenStoreWindowsRulesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly ConfigHome _home = new();

    public void Dispose() => _home.Dispose();

    [Fact]
    public void On_Windows_the_config_directory_is_under_APPDATA()
    {
        var appData = Path.Combine(_home.Path, "Roaming");
        Assert.Equal(Path.Combine(appData, "desk-mcp"), TokenStore.ConfigDirectory(n => n == "APPDATA" ? appData : "/ignored", windows: true));
        Assert.Null(TokenStore.ConfigDirectory(n => n == "XDG_CONFIG_HOME" ? "/x" : null, windows: true));
    }

    [Fact]
    public async Task On_Windows_the_store_writes_reads_and_locks_without_Unix_modes()
    {
        var dir = Path.Combine(_home.Path, "win", "desk-mcp");
        var store = new TokenStore(dir, ApiOrigin.TryParse("http://localhost:8080", live: false, out _)!, windows: true);
        store.Write("t-1");
        Assert.Equal(new SavedSignIn("http://localhost:8080", "t-1"), store.Read());
        using (await store.LockAsync(TimeSpan.Zero, Ct))
            Assert.True(File.Exists(store.FilePath + ".lock"));
    }

    [Fact]
    public void Hyphens_and_dots_in_the_origin_are_kept_in_the_file_name() =>
        Assert.EndsWith("https___my-desk.example.json",
            new TokenStore(_home.Path, ApiOrigin.TryParse("https://my-desk.example", live: true, out _)!).FilePath);
}

/// <summary>The process entry point: bad arguments print the usage and exit 2 before any I/O beyond stderr.</summary>
public sealed class ProgramEntryTests
{
    [Fact]
    public async Task Main_with_unknown_arguments_exits_2()
    {
        var main = typeof(DeskMcpApp).Assembly.GetType("Desk.Mcp.Program")!
            .GetMethod("Main", BindingFlags.NonPublic | BindingFlags.Static)!;
        var exit = await (Task<int>)main.Invoke(null, [new[] { "not-a-command" }])!;
        Assert.Equal(2, exit);
    }
}

public sealed class OriginAndTableEdgeTests
{
    [Theory]
    [InlineData("desk")]
    [InlineData("/api/meta")]
    public void Text_that_is_not_an_absolute_uri_is_refused(string text)
    {
        Assert.Null(ApiOrigin.TryParse(text, live: true, out var error));
        Assert.Contains("needs an origin", error);
    }

    [Fact]
    public void A_null_extra_value_is_rendered_as_json_null()
    {
        var o = JsonDocument.Parse(TableResult.Build(["id"], [new JsonArray(JsonValue.Create(1))], TableResult.MaxRows,
            new JsonObject { ["latest"] = null })).RootElement;
        Assert.Equal(JsonValueKind.Null, o.GetProperty("latest").ValueKind);
    }
}
