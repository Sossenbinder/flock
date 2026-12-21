using Testcontainers.PostgreSql;
using Xunit;

namespace Sample.Tests;

// Real Testcontainers, two images: what `scenarios.sh images` copies from one machine's Docker to another's.
public abstract class PostgresTests(string image) : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder(image).Build();

    public async ValueTask InitializeAsync() => await _db.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Answers()
    {
        var result = await _db.ExecScriptAsync("select 40 + 2;", TestContext.Current.CancellationToken);
        Assert.Contains("42", result.Stdout);
    }
}

public sealed class CurrentPostgresTests() : PostgresTests("postgres:18.3");

public sealed class PreviousPostgresTests() : PostgresTests("postgres:17.5-alpine");
