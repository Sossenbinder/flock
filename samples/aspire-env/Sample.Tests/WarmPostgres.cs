using Npgsql;

namespace Sample.Tests;

/// <summary>
/// What a fixture does with flock's warm environment (docs/warm-env.md): with FLOCK_SHARD_ID and the connection
/// string both set, use the warm Postgres and work in a database of its own, <c>s_&lt;FLOCK_SHARD_ID&gt;_&lt;id&gt;</c>,
/// dropped again at the end. The id is per fixture: one shard can hold several test classes (flock's own plans group
/// classes), and their fixtures start in parallel.
/// </summary>
public sealed class WarmPostgres : IAsyncLifetime
{
    public static string? ShardId => Environment.GetEnvironmentVariable("FLOCK_SHARD_ID");
    public static string? ConnectionString => Environment.GetEnvironmentVariable("ConnectionStrings__postgres");

    public string Database { get; } = $"s_{ShardId}_{Guid.NewGuid().ToString("N")[..8]}";
    public NpgsqlDataSource? DataSource { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (ShardId is null || ConnectionString is null)
            return; // the tests assert on this
        await using (var admin = new NpgsqlConnection(ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{Database}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        DataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(ConnectionString) { Database = Database }.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is null)
            return;
        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(ConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Database}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}
