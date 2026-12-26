using System.CommandLine;

namespace Flock;

/// <summary>What the command line says about itself: mistyped commands, paths in the help, shell completion.</summary>
public static class CommandLineText
{
    /// <summary><paramref name="path"/> with <c>~</c> for the home directory.</summary>
    public static string Short(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 1 && path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    private const string UtilLinux = "/usr/bin/flock";

    /// <summary>
    /// A line per mistake and where to read more, in place of the whole help. Null when there is no mistake, only no command
    /// yet (<c>flock</c>, <c>flock fleet</c>): the help is the answer to that.
    /// </summary>
    public static string? Usage(ParseResult parsed)
    {
        var command = string.Join(' ', new[] { "flock" }.Concat(Platform.CommandPath(parsed.CommandResult)));
        var unknown = parsed.UnmatchedTokens;
        var groups = parsed.CommandResult.Command.Subcommands.Count > 0;
        if (groups && unknown.Count == 0)
            return null;
        // A group without a command says "Required command was not provided" as well, and names each word after an unknown one.
        var lines = groups
            ? [$"'{unknown[0]}' is not a command of {command}{Suggest(unknown[0], parsed.CommandResult.Command.Subcommands.Select(c => c.Name))}"]
            : unknown.Select(u => $"'{u}' is not an option of {command}{Suggest(u, Options(parsed.CommandResult.Command).Concat(parsed.RootCommandResult.Command.Options.Where(o => o.Recursive).Select(o => o.Name)))}")
                .Concat(parsed.Errors.Where(e => !unknown.Any(u => e.Message.Contains($"'{u}'", StringComparison.Ordinal))).Select(e => e.Message.TrimEnd('.')))
                .Distinct(StringComparer.Ordinal).ToArray();
        // `flock -n /tmp/lock command`, `flock 9`: meant for util-linux's flock, which this one now hides in an interactive shell.
        if (groups && command == "flock" && (unknown[0].StartsWith('-') || unknown[0].Contains('/') || unknown[0].All(char.IsAsciiDigit)))
            lines = [$"this runs .NET tests; the flock that locks files is {UtilLinux}"];
        return string.Join('\n', lines.Select(l => $"flock: {l}").Append($"See {command} --help"));
    }

    private static IEnumerable<string> Options(Command command) => command.Options.Select(o => o.Name);

    private static string Suggest(string typed, IEnumerable<string> names)
    {
        var best = names.Select(n => (Name: n, Distance: Distance(typed, n))).OrderBy(x => x.Distance).FirstOrDefault();
        return best.Name is not null && best.Distance <= Math.Max(2, typed.Length / 3) ? $". Did you mean {best.Name}?" : "";
    }

    /// <summary>Letters to insert, delete, replace or swap with their neighbour.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
            for (var j = 0; j <= b.Length; j++)
                d[i, j] = i == 0 || j == 0 ? i + j
                    : Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]) + 1, d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        for (var i = 2; i <= a.Length; i++)
            if (a.Length == b.Length && a[i - 1] == b[i - 2] && a[i - 2] == b[i - 1] && a[..(i - 2)] == b[..(i - 2)] && a[i..] == b[i..])
                return 1;
        return d[a.Length, b.Length];
    }

    /// <summary>The shell asks this flock itself (System.CommandLine's <c>[suggest]</c>), so completion always fits the version.</summary>
    public static string Completion(string shell, string flock)
    {
        var path = UiActions.ShellQuote(flock);
        return shell switch
        {
            "bash" => $$"""
                _flock() { local IFS=$'\n'; COMPREPLY=($({{path}} "[suggest:$COMP_POINT]" "$COMP_LINE" 2>/dev/null)); }; complete -o default -F _flock flock  # flock completion bash >> ~/.bashrc
                """,
            "zsh" => $$"""
                _flock() { local -a found=("${(@f)$({{path}} "[suggest:$CURSOR]" "$BUFFER" 2>/dev/null)}"); compadd -a found }; compdef _flock flock  # flock completion zsh >> ~/.zshrc, after compinit
                """,
            _ => $"complete -e -c flock; complete -c flock -f -a '({path.Replace("\\", "\\\\").Replace("'", "\\'")} \"[suggest:\"(commandline -C)\"]\" (commandline -p) 2>/dev/null)'  # flock completion fish > ~/.config/fish/completions/flock.fish",
        };
    }
}
