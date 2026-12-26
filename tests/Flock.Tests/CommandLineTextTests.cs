using System.CommandLine;

namespace Flock.Tests;

public class CommandLineTextTests
{
    private static readonly RootCommand Root = new()
    {
        new Command("test") { new Option<bool>("--local"), new Option<int>("--agent-wait") },
        new Command("fleet") { new Command("status"), new Command("drain") { new Argument<string>("machine") } },
        new Option<string>("--fleet-file") { Recursive = true },
    };

    [Theory]
    [InlineData("tset", "flock: 'tset' is not a command of flock. Did you mean test?\nSee flock --help")]
    [InlineData("frobnicate --x", "flock: 'frobnicate' is not a command of flock\nSee flock --help")]
    [InlineData("fleet statsu", "flock: 'statsu' is not a command of flock fleet. Did you mean status?\nSee flock fleet --help")]
    [InlineData("test --lcoal", "flock: '--lcoal' is not an option of flock test. Did you mean --local?\nSee flock test --help")]
    [InlineData("test --fleet-fil x", "flock: '--fleet-fil' is not an option of flock test. Did you mean --fleet-file?\nflock: 'x' is not an option of flock test\nSee flock test --help")]
    [InlineData("fleet drain", "flock: Required argument 'machine' missing for command: 'drain'\nSee flock fleet drain --help")]
    [InlineData("-n /tmp/lock true", "flock: this runs .NET tests; the flock that locks files is /usr/bin/flock\nSee flock --help")]
    [InlineData("/tmp/lock true", "flock: this runs .NET tests; the flock that locks files is /usr/bin/flock\nSee flock --help")]
    [InlineData("9", "flock: this runs .NET tests; the flock that locks files is /usr/bin/flock\nSee flock --help")]
    [InlineData("fleet", null)] // no mistake: the help
    [InlineData("", null)]
    public void A_mistyped_command_gets_a_line_not_the_whole_help(string line, string? expected) =>
        Assert.Equal(expected, CommandLineText.Usage(Root.Parse(line)));

    [Fact]
    public void A_value_that_does_not_parse_is_named() =>
        Assert.Contains("'soon'", CommandLineText.Usage(Root.Parse("test --agent-wait soon")));

    [Fact]
    public void Paths_below_home_are_short()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal("~/.config/flock", CommandLineText.Short(home + "/.config/flock"));
        Assert.Equal(home + "x/y", CommandLineText.Short(home + "x/y"));
    }

    [Theory]
    [InlineData("bash", "_flock flock")]
    [InlineData("zsh", "compdef _flock flock")]
    [InlineData("fish", "complete -c flock")]
    public void Completion_asks_this_flock(string shell, string expected)
    {
        var line = CommandLineText.Completion(shell, "/a b/flock");
        Assert.Contains(expected, line);
        Assert.Contains("a b/flock", line);
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public void Completion_in_fish_survives_a_quote_in_the_path() =>
        Assert.Contains("""-a '(\'/it\'\\\'\'s/flock\' "[suggest:""", CommandLineText.Completion("fish", "/it's/flock"));
}
