using System.Text;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// Colours the lines flock prints to a terminal: verdicts, what passed and failed, and the time in front less bright. Only by what a
/// line says, so the code that writes it knows nothing of colours, and a pipe or a file gets the plain text.
/// </summary>
public sealed partial class TerminalColors(TextWriter inner) : TextWriter
{
    public override Encoding Encoding => inner.Encoding;
    public override void Write(char value) => inner.Write(value);
    public override void Write(string? value) => inner.Write(value);
    public override void Flush() => inner.Flush();
    public override void WriteLine() => inner.WriteLine();
    public override void WriteLine(string? value) =>
        inner.WriteLine(value is null ? null : string.Join('\n', value.Split('\n').Select(Line)));

    /// <summary>Turned on where a person reads: not when redirected, with <c>NO_COLOR</c> (no-color.org) or a terminal that has none.</summary>
    public static void Use()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) || Environment.GetEnvironmentVariable("TERM") is null or "" or "dumb")
            return;
        if (!Console.IsOutputRedirected)
            Console.SetOut(new TerminalColors(Console.Out));
        if (!Console.IsErrorRedirected)
            Console.SetError(new TerminalColors(Console.Error));
    }

    public static string Line(string line)
    {
        if (Head().Match(line) is { Success: true } head)
            line = Paint(head.Groups[1], line, Code(head.Groups[1].Value));
        else if (Outcome().Match(line) is { Success: true } outcome)
            line = Paint(outcome.Groups[1], line, Code(outcome.Groups[1].Value));
        return Time().Replace(line, "\e[2m$0\e[0m");
    }

    private static string Paint(Group word, string line, string code) =>
        $"{line[..word.Index]}\e[{code}m{word.Value}\e[0m{line[(word.Index + word.Length)..]}";

    private static string Code(string word) => word switch
    {
        "PASSED" => "1;32",
        "FAILED" => "1;31",
        "CANCELLED" => "1;33",
        "ok" or "passed" => "32",
        "WARN" or "warning" => "33",
        _ => "31",
    };

    // The verdict, a doctor's line, a warning.
    [GeneratedRegex(@"^(?: {0,2})(PASSED(?=:)|FAILED(?=:)|CANCELLED(?=:)|warning(?=:)|ok(?= )|FAIL(?= )|WARN(?= ))")]
    private static partial Regex Head();

    // "12:00:01 [server] Shop.Tests-1 passed (3 s)" and the RESULT column of the table.
    [GeneratedRegex(@"^(?:\d\d:\d\d:\d\d \[[^\]]+\] \S+ |\S.*?  )(passed|failed|timed out|machine lost)(?= \(|  |$)")]
    private static partial Regex Outcome();

    [GeneratedRegex(@"^\d\d:\d\d:\d\d(?= )")]
    private static partial Regex Time();
}
