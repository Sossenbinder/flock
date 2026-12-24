using System.Text;

namespace Flock;

/// <summary>
/// Builds bash scripts that are sent on stdin (<c>bash -s</c>). Every dynamic value is embedded base64-encoded
/// and decoded on the host, so no value ever passes through shell quoting.
/// </summary>
public sealed class BashScript
{
    private readonly StringBuilder _sb = new();

    public BashScript()
    {
        _sb.Append("set -u\n");
        // No core files: a .NET without ICU, which a setup's checks run into, leaves one in $HOME; .NET 11's MSBuild nodes,
        // which crash now and then, in the worktree.
        _sb.Append("ulimit -S -c 0\n");
        _sb.Append("__flock_d() { printf '%s' \"$1\" | base64 -d; }\n");
    }

    public static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    /// <summary>Declares <c>NAME</c> holding <paramref name="value"/> verbatim.</summary>
    public BashScript Var(string name, string value)
    {
        _sb.Append(name).Append("=\"$(__flock_d '").Append(B64(value)).Append("')\"\n");
        return this;
    }

    /// <summary>Declares the bash array <c>NAME</c> holding <paramref name="values"/> verbatim.</summary>
    public BashScript Array(string name, IEnumerable<string> values)
    {
        _sb.Append(name).Append("=(");
        foreach (var v in values)
            _sb.Append(" \"$(__flock_d '").Append(B64(v)).Append("')\"");
        _sb.Append(" )\n");
        return this;
    }

    /// <summary>Appends static script text. Must not contain interpolated user data.</summary>
    public BashScript Line(string text)
    {
        _sb.Append(text);
        if (!text.EndsWith('\n'))
            _sb.Append('\n');
        return this;
    }

    /// <summary>
    /// The whole script is one function, called on the last line. bash reads a script from a pipe incrementally, so
    /// without this a command that reads stdin (the worktree lock holder's <c>read</c>) would consume the rest of
    /// the script text instead of waiting for EOF.
    /// </summary>
    public override string ToString() => "__flock_main() {\n" + _sb + "}\n__flock_main\n";
}
