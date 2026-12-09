using System.Text.RegularExpressions;
using Npgsql;

namespace Sample.Tests;

public sealed class CustomersTests(WarmPostgres pg) : IClassFixture<WarmPostgres>
{
    [Fact]
    public void Gets_a_flock_shard_id()
    {
        Assert.NotNull(WarmPostgres.ShardId);
        Assert.Matches(new Regex("^[a-z][a-z0-9]{0,29}$"), WarmPostgres.ShardId);
    }

    [Fact]
    public async Task Gets_a_working_connection_string_and_its_own_database()
    {
        Assert.False(string.IsNullOrEmpty(WarmPostgres.ConnectionString), "ConnectionStrings__postgres is not set: no warm environment");
        Assert.NotNull(pg.DataSource);

        await using var cmd = pg.DataSource.CreateCommand("CREATE TABLE customers (id int); INSERT INTO customers VALUES (1), (2); SELECT current_database(), count(*) FROM customers");
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(pg.Database, reader.GetString(0));
        Assert.Equal(2, reader.GetInt64(1));
    }
}
