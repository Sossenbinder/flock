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
        _sb.Append(Portable).Append('\n');
    }

    /// <summary>
    /// What macOS lacks and a local run needs: <c>setsid</c>, util-linux <c>flock</c>, <c>timeout</c>, <c>nproc</c> and <c>/proc/loadavg</c>.
    /// perl, which macOS ships, makes the same system calls. util-linux <c>flock</c> is looked up on the system's default
    /// PATH (<c>command -p</c>), so this tool, installed as <c>flock</c> in ~/.dotnet/tools, cannot shadow it.
    /// </summary>
    private const string Portable = """
        # Sets __FLOCK_REPLACED to text $3 with every $1 as $2. Not ${text//token/"value"}: the bash 3.2 of macOS keeps those quotes.
        __flock_replace() {
          local rest="$3"; __FLOCK_REPLACED=""
          while [[ "$rest" == *"$1"* ]]; do __FLOCK_REPLACED="$__FLOCK_REPLACED${rest%%"$1"*}$2"; rest="${rest#*"$1"}"; done
          __FLOCK_REPLACED="$__FLOCK_REPLACED$rest"
        }
        if [ "$(uname -s)" = Darwin ]; then
          command -v timeout >/dev/null 2>&1 || timeout() { shift; "$@"; }
          __flock_util() { perl -e 'use Fcntl ":flock"; my ($wait, $fd) = @ARGV; open(my $f, ">&=", $fd) or exit 1; my $until = time + $wait; until (flock($f, LOCK_EX | LOCK_NB)) { exit 1 if time >= $until; select(undef, undef, undef, 0.2) }' "$([ "$1" = -w ] && echo "$2" || echo 0)" "${!#}"; }
          __flock_setsid() { exec perl -MPOSIX -e 'POSIX::setsid(); $SIG{INT} = $SIG{QUIT} = "DEFAULT"; exec { $ARGV[0] } @ARGV; exit 127' "$@"; }
          __flock_missing() { :; }
          __flock_load() { echo "$(sysctl -n vm.loadavg | tr -d '{}' | awk '{ print $1 }' | tr , .) $(sysctl -n hw.ncpu)"; }
        else
          if command -pv flock >/dev/null 2>&1; then __flock_util() { command -p flock "$@"; }; else __flock_util() { flock "$@"; }; fi
          __flock_setsid() { exec setsid -w "$@"; }
          # Tried, not looked up: BusyBox (Alpine) has tools of these names without the options.
          __flock_missing() { __flock_util --version >/dev/null 2>&1 || echo flock; setsid -w true 2>/dev/null || echo setsid; }
          __flock_load() { local l1; read -r l1 _ < /proc/loadavg; echo "$l1 $(nproc)"; }
        fi
        """;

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
