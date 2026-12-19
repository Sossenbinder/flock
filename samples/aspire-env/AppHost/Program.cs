// The test environment flock keeps warm on each host (docs/warm-env.md): one persistent Postgres. Once it is
// healthy, the AppHost writes the environment file flock waits for. flock passes its variables to every shard.
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// A fixed password: a persistent container keeps the password it was created with, so a generated one would stop
// matching after the AppHost restarts.
var password = builder.AddParameter("postgres-password", "flock-sample", secret: true);
// A fleet agent exports FLOCK_AGENT (docs/fleet.md). Where several agents share one Docker daemon (the fleet sandbox),
// a fixed container name would make them share, and purge, one container; the suffix keeps one per agent.
var agent = Environment.GetEnvironmentVariable("FLOCK_AGENT");
var postgres = builder.AddPostgres("postgres", password: password)
    .WithContainerName(string.IsNullOrEmpty(agent) ? "flock-sample-postgres" : $"flock-sample-postgres-{agent}")
    .WithLifetime(ContainerLifetime.Persistent)
    .WithArgs("-c", "max_connections=500");

var app = builder.Build();
await app.StartAsync();

var envFile = Environment.GetEnvironmentVariable("FLOCK_ENV_FILE");
if (!string.IsNullOrEmpty(envFile))
{
    var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
    await notifications.WaitForResourceHealthyAsync(postgres.Resource.Name);
    var connectionString = await postgres.Resource.GetConnectionStringAsync();

    var json = JsonSerializer.Serialize(new
    {
        ready = true,
        variables = new Dictionary<string, string?> { ["ConnectionStrings__postgres"] = connectionString },
    });
    // Write then rename, so flock never reads half a file.
    var tmp = envFile + ".tmp";
    await File.WriteAllTextAsync(tmp, json);
    File.Move(tmp, envFile, overwrite: true);
}

await app.WaitForShutdownAsync();
