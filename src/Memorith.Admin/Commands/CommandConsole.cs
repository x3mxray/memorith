using System.Text;

namespace Memorith.Admin.Commands;

/// <summary>The console a command talks to; tests replace it to feed stdin and the environment.</summary>
internal sealed record CommandConsole(
    TextReader In,
    TextWriter Out,
    TextWriter Error,
    bool IsInteractive,
    Func<string, string?> GetEnvironmentVariable,
    Func<string, string?> ReadSecret)
{
    public static CommandConsole System { get; } = new(
        Console.In,
        Console.Out,
        Console.Error,
        !Console.IsInputRedirected,
        Environment.GetEnvironmentVariable,
        ReadMaskedLine);

    /// <summary>Reads a line from the terminal without echoing it (an asterisk per character).</summary>
    private static string? ReadMaskedLine(string prompt)
    {
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                    Console.Write("\b \b");
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
                Console.Write('*');
            }
        }
    }
}
