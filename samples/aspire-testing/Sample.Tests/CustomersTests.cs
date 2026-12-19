namespace Sample.Tests;

public sealed class CustomersTests(AppFixture app) : IClassFixture<AppFixture>
{
    [Fact]
    public async Task Has_a_database_of_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        // The table name is fixed: a Postgres shared with another class would fail here with "already exists".
        await using var cmd = app.DataSource.CreateCommand("CREATE TABLE customers (id int); INSERT INTO customers VALUES (1), (2), (3); SELECT count(*) FROM customers");
        Assert.Equal(3L, await cmd.ExecuteScalarAsync(ct));
    }

    [Fact]
    public async Task Answers_queries()
    {
        await using var cmd = app.DataSource.CreateCommand("SELECT current_database()");
        Assert.Equal("shop", await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }
}
