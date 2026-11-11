namespace Desk.Mcp;

/// <summary>Where <c>desk-mcp login</c> reads the email and the password: the terminal, never arguments or the environment.</summary>
internal interface ICredentialPrompt
{
    /// <summary>False when there is no terminal to prompt on (input redirected).</summary>
    bool Interactive { get; }

    string ReadLine(string prompt);

    /// <summary>Reads without echoing.</summary>
    string ReadSecret(string prompt);
}

/// <summary>The terminal prompt. The console is passed in (input, error, key reader) so tests can drive it.</summary>
internal sealed class ConsolePrompt(Func<bool> inputRedirected, TextReader input, TextWriter error, Func<ConsoleKeyInfo> readKey)
    : ICredentialPrompt
{
    public ConsolePrompt()
        : this(static () => Console.IsInputRedirected, Console.In, Console.Error, static () => Console.ReadKey(intercept: true))
    {
    }

    public bool Interactive => !inputRedirected();

    public string ReadLine(string prompt)
    {
        error.Write(prompt);
        return input.ReadLine() ?? "";
    }

    public string ReadSecret(string prompt)
    {
        error.Write(prompt);
        var chars = new List<char>();
        while (readKey() is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); }
            else if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
        }
        error.WriteLine();
        return new string([.. chars]);
    }
}
