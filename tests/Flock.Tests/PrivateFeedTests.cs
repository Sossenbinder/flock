namespace Flock.Tests;

public class PrivateFeedTests
{
    private const string Login = "me:t0ken";

    private static string Output(string url, string second) =>
        $"a.csproj : error NU1301: Unable to load the service index for source {url}.\na.csproj : error NU1301:   {second}\n";

    [Fact]
    public void A_refused_login_names_the_feed_and_the_command()
    {
        var said = PrivateFeed.Describe(Output("https://nuget.corp.example/v3/index.json", "Response status code does not indicate success: 401 (Unauthorized)."));
        Assert.StartsWith("the NuGet feed https://nuget.corp.example/v3/index.json asks for a login", said);
        Assert.Contains("dotnet nuget add source https://nuget.corp.example/v3/index.json --name", said);
        Assert.Contains("https://f/x", PrivateFeed.Describe("error NU1301: Failed to retrieve information about 'A' from remote source 'https://f/x'.\n  403 (Forbidden)"));
    }

    [Fact]
    public void The_command_works_as_it_is_printed()
    {
        var said = PrivateFeed.Describe(Output("http://feed:81/v3/index.json", "401 (Unauthorized)"), "~/.dotnet/dotnet");
        Assert.Contains("cd ~ && ~/.dotnet/dotnet nuget add source http://feed:81/v3/index.json", said);
        Assert.EndsWith("--allow-insecure-connections", said);

        using var home = new TempDir();
        var (mine, theirs) = (Path.Combine(home.Path, ".dotnet"), Path.Combine(home.Path, "usr"));
        foreach (var dir in new[] { mine, theirs })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "dotnet"), "");
        }
        Assert.Equal("~/.dotnet/dotnet", PrivateFeed.DotnetHere($"/nowhere:{mine}:{theirs}", home.Path));
        Assert.Equal("dotnet", PrivateFeed.DotnetHere($"{theirs}:{mine}", home.Path));
        Assert.Equal("dotnet", PrivateFeed.DotnetHere(null, home.Path));
    }

    [Fact]
    public void Other_failures_are_not_about_a_login()
    {
        Assert.Null(PrivateFeed.Describe(Output("https://f/index.json", "Connection refused (f:443)")));
        Assert.Null(PrivateFeed.Describe("A.cs(1,1): error CS1002: ; expected"));
        Assert.Null(PrivateFeed.Describe(null));
    }

    [Fact]
    public void A_login_in_a_url_is_never_repeated()
    {
        Assert.DoesNotContain("t0ken", PrivateFeed.Describe(Output($"https://{Login}@f/index.json", "401 (Unauthorized)")));
        Assert.Equal("source https://***@f/x and git@host:repo, a@b.c", PrivateFeed.Redact($"source https://{Login}@f/x and git@host:repo, a@b.c"));
        Assert.Equal("ssh://dev@h see http://h:80/a@b", PrivateFeed.Redact("ssh://dev@h see http://h:80/a@b"));
    }
}
