using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Npgsql;

namespace Sample.Tests;

/// <summary>
/// Starts the AppHost for one test class with Aspire.Hosting.Testing: a Postgres of its own, on a random port, removed
/// when the class is done. Every shard, on every machine, therefore has isolated resources and pays their start-up.
/// </summary>
public sealed class AppFixture : IAsyncLifetime
{
    private DistributedApplication? _app;

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AspireTesting_AppHost>(ct);
        _app = await builder.BuildAsync(ct);
        await _app.StartAsync(ct);
        // Image pulls and several shards starting containers on one Docker daemon make the first start slow.
        await _app.ResourceNotifications.WaitForResourceHealthyAsync("shop", ct).WaitAsync(TimeSpan.FromMinutes(3), ct);
        DataSource = NpgsqlDataSource.Create(await _app.GetConnectionStringAsync("shop", ct)
                                             ?? throw new InvalidOperationException("no connection string for shop"));
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is not null)
            await DataSource.DisposeAsync();
        if (_app is not null)
            await _app.DisposeAsync();
    }
}
