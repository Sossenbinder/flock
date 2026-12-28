using System.Collections.Concurrent;
using Flock.Fleet;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Runtime.Hosting;
using Orleans.Serialization;
using Orleans.Storage;
using Orleans.TestingHost;

namespace Flock.Fleet.Tests;

/// <summary>
/// Grain storage shared by every silo of the in-process test cluster, as Redis is in a real fleet: it outlives any
/// one silo, so a run grain that moves after its silo dies finds its state. Values are stored serialized, so no
/// silo shares an object with another.
/// </summary>
public sealed class SharedStorage(Serializer serializer) : IGrainStorage
{
    private static readonly ConcurrentDictionary<string, (byte[] Data, int ETag)> Store = new();

    /// <summary>Makes the next write of a key ending in this suffix fail, as a Redis timeout would.</summary>
    public static string? FailNextWriteOf { get; set; }

    private static string Key(string state, GrainId id) => $"{state}/{id}";

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (Store.TryGetValue(Key(stateName, grainId), out var stored))
        {
            grainState.State = serializer.Deserialize<T>(stored.Data);
            grainState.RecordExists = true;
            grainState.ETag = stored.ETag.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return Task.CompletedTask;
    }

    public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        var key = Key(stateName, grainId);
        if (FailNextWriteOf is { } failing && key.EndsWith(failing, StringComparison.Ordinal))
        {
            FailNextWriteOf = null;
            throw new IOException("simulated storage timeout");
        }
        lock (Store)
        {
            // ETag check, as the Redis provider does it.
            var current = Store.TryGetValue(key, out var stored) ? stored.ETag.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            if (current != grainState.ETag)
                throw new InconsistentStateException($"ETag conflict: stored {current}, grain has {grainState.ETag}");
            var next = (stored.Data is null ? 0 : stored.ETag) + 1;
            Store[key] = (serializer.SerializeToArray(grainState.State), next);
            grainState.RecordExists = true;
            grainState.ETag = next.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return Task.CompletedTask;
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        Store.TryRemove(Key(stateName, grainId), out _);
        grainState.RecordExists = false;
        grainState.ETag = null;
        return Task.CompletedTask;
    }

    /// <summary>Plays another activation of the grain: changes the stored state behind the active one's back.</summary>
    public static void WriteBehind<T>(Serializer serializer, string stateName, string grainKeySuffix, Func<T, T> change)
    {
        lock (Store)
        {
            var key = Store.Keys.Single(k => k.StartsWith(stateName + "/", StringComparison.Ordinal) && k.EndsWith(grainKeySuffix, StringComparison.Ordinal));
            var stored = Store[key];
            Store[key] = (serializer.SerializeToArray(change(serializer.Deserialize<T>(stored.Data)!)), stored.ETag + 1);
        }
    }
}

public sealed class FleetClusterFixture : IAsyncLifetime
{
    public TestCluster Cluster { get; private set; } = null!;

    /// <summary>Where the silos' content stores live: one directory per silo name.</summary>
    public static readonly string StoreRoot = Path.Combine(Path.GetTempPath(), "flock-fleet-stores-" + Guid.NewGuid().ToString("N")[..10]);

    private sealed class SiloConfig : ISiloConfigurator
    {
        public void Configure(ISiloBuilder silo)
        {
            FleetConfig.AddFleetPlacement(silo, transient: false);
            // Each silo plays one machine with its own store, named after the silo (as an agent's silo is named after its machine).
            silo.Services.AddSingleton(sp => new ContentStore(Path.Combine(StoreRoot, sp.GetRequiredService<ILocalSiloDetails>().Name)));
            // ... and its own Docker, a script (FakeDocker).
            silo.Services.AddSingleton(sp => FakeDocker.ShareOf(sp.GetRequiredService<ILocalSiloDetails>().Name));
            silo.Services.AddGrainStorage(FleetStorage.Name, (sp, _) => ActivatorUtilities.CreateInstance<SharedStorage>(sp));
            silo.Services.Configure<RunGrainOptions>(o =>
            {
                o.TickPeriod = TimeSpan.FromMilliseconds(200);
                o.LeaseTimeout = TimeSpan.FromSeconds(30);
                o.ClientTimeout = TimeSpan.FromSeconds(60);
            });
            silo.Configure<ClusterMembershipOptions>(o =>
            {
                o.ProbeTimeout = TimeSpan.FromSeconds(1);
                o.NumMissedProbesLimit = 2;
                o.NumVotesForDeathDeclaration = 1;
            });
        }
    }

    public async ValueTask InitializeAsync()
    {
        var builder = new TestClusterBuilder(3);
        builder.AddSiloBuilderConfigurator<SiloConfig>();
        Cluster = builder.Build();
        await Cluster.DeployAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Cluster.StopAllSilosAsync();
        await Cluster.DisposeAsync();
        try { Directory.Delete(StoreRoot, recursive: true); } catch { /* best effort */ }
    }
}

[CollectionDefinition(nameof(FleetCluster))]
public sealed class FleetCluster : ICollectionFixture<FleetClusterFixture>;

[Collection(nameof(FleetCluster))]
public sealed class RunGrainTests(FleetClusterFixture fixture)
{
    private IGrainFactory Grains => fixture.Cluster.Client;

    private static string PlanJson(params (string Id, double Seconds)[] shards) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            repoName = "Repo",
            shards = shards.Select(s => new { id = s.Id, project = "T/T.csproj", filter = $"F~{s.Id}", estimatedSeconds = s.Seconds }),
        });

    private static RunSpec Spec(string runId, string planJson) => new(runId, "Repo", "abc123abc123abc", planJson, null, null, null,
        "https://c/git", "https://c/results", "test", FleetProtocol.Version, 900, 2, true, null);

    private static string NewRunId() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<List<FleetEvent>> DrainEvents(IRunGrain run)
    {
        var all = new List<FleetEvent>();
        long since = 0;
        while (true)
        {
            var page = await run.GetEvents(since, TimeSpan.Zero);
            if (page.Events.Length == 0)
                return all;
            all.AddRange(page.Events);
            since = page.Events[^1].Seq;
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_run_goes_from_start_to_collect_through_the_grains()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        Assert.True((await run.GetEvents(0, TimeSpan.Zero)).Unknown); // so is one the store has lost: the client ends
        await run.Start(Spec(runId, PlanJson(("a", 10), ("b", 20))));
        Assert.False((await run.GetEvents(0, TimeSpan.Zero)).Unknown);
        Assert.Contains(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetActiveRuns(), r => r.RunId == runId);

        Assert.True((await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null)).Accepted);
        await run.Prepared("m1", "s1");
        var first = (await run.Take("m1", "s1", 0)).Lease!;
        Assert.Equal("b", first.Shard.Id);
        Assert.True(await run.Renew(first.LeaseId));
        Assert.True(await run.Complete(first.LeaseId, new AttemptReport(Outcomes.Passed, 2, 0, "b.trx", null, null)));
        var second = (await run.Take("m1", "s1", 0)).Lease!;
        await run.Complete(second.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, "a.trx", null, null));
        Assert.True((await run.Take("m1", "s1", 0)).Done);

        var page = await run.GetEvents(0, TimeSpan.Zero);
        Assert.True(page.Done);
        var outcome = await run.Collect();
        Assert.Equal(2, outcome.Attempts.Length);
        Assert.All(outcome.Attempts, a => Assert.Equal(Outcomes.Passed, a.Outcome));
        Assert.DoesNotContain(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetActiveRuns(), r => r.RunId == runId);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_long_poll_returns_as_soon_as_something_happens()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 1))));
        var since = (await DrainEvents(run))[^1].Seq;

        var poll = run.GetEvents(since, TimeSpan.FromSeconds(20));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(poll.IsCompleted);
        // While the poll waits, other calls still get through (it interleaves).
        Assert.True((await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null)).Accepted);
        var page = await poll.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(page.Events, e => e.Kind == FleetEventKind.Raw && e.Json!.Contains("hostJoined"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_attempts_of_a_silo_that_stops_go_to_another_machine()
    {
        // The "agent" m1 is the third silo: when it stops, Orleans marks it dead and the run grain (wherever it
        // lives; if it was on that silo, it comes back elsewhere from storage) requeues its attempt.
        var victim = fixture.Cluster.SecondarySilos[^1];
        var deadSilo = victim.SiloAddress.ToParsableString();
        var aliveSilo = fixture.Cluster.Primary!.SiloAddress.ToParsableString();
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 10))));
        await run.Join("m1", deadSilo, 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m1", deadSilo);
        await run.Join("m2", aliveSilo, 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m2", aliveSilo);
        var lease = (await run.Take("m1", deadSilo, 0)).Lease!;
        Assert.Null((await run.Take("m2", aliveSilo, 0)).Lease);

        await fixture.Cluster.StopSiloAsync(victim, TestContext.Current.CancellationToken);

        ShardLease? retry = null;
        for (var i = 0; i < 100 && retry is null; i++)
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            try { retry = (await run.Take("m2", aliveSilo, 0)).Lease; }
            catch (Exception) { /* the grain may be moving */ }
        }
        Assert.NotNull(retry);
        Assert.Equal("a", retry.Shard.Id);
        Assert.Equal(2, retry.Attempt);
        Assert.False(await run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));

        var events = await DrainEvents(run);
        var lost = Assert.Single(events, e => e.Kind == FleetEventKind.Finished);
        Assert.Equal(Outcomes.HostLost, lost.Finished!.Outcome);
        Assert.Equal(2, lost.RetryAttempt);
        Assert.Contains(events, e => e.Kind == FleetEventKind.Raw && e.Json!.Contains("hostDropped") && e.Json!.Contains("m1"));

        await fixture.Cluster.StartAdditionalSiloAsync();
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Run_state_survives_the_grain_being_deactivated()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 1), ("b", 2))));
        await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m1", "s1");
        var lease = (await run.Take("m1", "s1", 0)).Lease!;
        var before = await DrainEvents(run);

        await Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero).WaitAsync(TestContext.Current.CancellationToken);

        var after = await DrainEvents(run);
        Assert.Equal(before.Select(e => e.Seq), after.Take(before.Count).Select(e => e.Seq));
        var reactivated = Assert.Single(after.Skip(before.Count));
        Assert.Contains(EventTypes.CoordinatorActivated, reactivated.Json);
        Assert.True(await run.Renew(lease.LeaseId));
        Assert.True(await run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_write_by_another_activation_is_reloaded_and_the_operation_applied_once()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 1), ("b", 2))));
        await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m1", "s1");
        var lease = (await run.Take("m1", "s1", 0)).Lease!;

        // A zombie activation (a paused silo coming back) records an event the live activation has not seen.
        var serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();
        SharedStorage.WriteBehind<RunState>(serializer, "run", runId, state =>
        {
            new RunQueue(state).Raw(new RunEvent { Type = "zombieWasHere" });
            return state;
        });

        Assert.True(await run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
        var events = await DrainEvents(run);
        Assert.Single(events, e => e.Json?.Contains("zombieWasHere") == true);
        Assert.Single(events, e => e.Kind == FleetEventKind.Finished);
        Assert.False(await run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
        Assert.Equal("a", (await run.Take("m1", "s1", 0)).Lease!.Shard.Id);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_failed_write_leaves_nothing_half_done_and_the_retry_applies()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 1))));
        await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m1", "s1");
        var lease = (await run.Take("m1", "s1", 0)).Lease!;
        var before = (await DrainEvents(run)).Count;

        SharedStorage.FailNextWriteOf = runId;
        await Assert.ThrowsAnyAsync<Exception>(() => run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
        Assert.Equal(before, (await DrainEvents(run)).Count);
        Assert.False((await run.GetEvents(0, TimeSpan.Zero)).Done);

        Assert.True(await run.Complete(lease.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
        Assert.True((await run.GetEvents(0, TimeSpan.Zero)).Done);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_lease_granted_by_another_activation_is_renewed_not_refused()
    {
        var runId = NewRunId();
        var run = Grains.GetGrain<IRunGrain>(runId);
        await run.Start(Spec(runId, PlanJson(("a", 1))));
        await run.Join("m1", "s1", 1, "test", FleetProtocol.Version, null);
        await run.Prepared("m1", "s1");

        // The zombie hands out the lease; the live activation has not seen it.
        var serializer = fixture.Cluster.Client.ServiceProvider.GetRequiredService<Serializer>();
        ShardLease? granted = null;
        SharedStorage.WriteBehind<RunState>(serializer, "run", runId, state =>
        {
            granted = new RunQueue(state).Take("m1", "s1", 0).Lease;
            return state;
        });
        Assert.True(await run.Renew(granted!.LeaseId));
        Assert.True(await run.Complete(granted.LeaseId, new AttemptReport(Outcomes.Passed, 1, 0, null, null, null)));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Machines_report_to_the_fleet_and_can_be_drained()
    {
        var machine = Grains.GetGrain<IMachineGrain>("m-status");
        var status = new MachineStatus("m-status", fixture.Cluster.Primary!.SiloAddress.ToParsableString(), "test", FleetProtocol.Version,
            4, 0.25, 8000, 6000, 2, 1, true, "10.0.100", [new WarmEnvInfo("Repo", "abcd", true, true, ":18888")], ["r1"], DateTimeOffset.UtcNow);
        Assert.False(await machine.Report(status));
        var view = Assert.Single(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines(), m => m.Status.Name == "m-status");
        Assert.True(view.Online);
        Assert.Equal(0.25, view.Status.CpuLoad);
        Assert.Equal("abcd", view.Status.Environments[0].EnvKey);

        await machine.SetDrain(true);
        // The fleet shows it at once (flock fleet status, flock ui), before the agent's next report.
        Assert.True(Assert.Single(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines(), m => m.Status.Name == "m-status").Status.Draining);
        Assert.True(await machine.Report(status));
        Assert.True(Assert.Single(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines(), m => m.Status.Name == "m-status").Status.Draining);
        await machine.SetDrain(false);
        Assert.False(await machine.Report(status));
        Assert.False(Assert.Single(await Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines(), m => m.Status.Name == "m-status").Status.Draining);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_new_activation_of_the_machines_grain_takes_the_drain_from_the_agent()
    {
        // Orleans ends the activation when another machine's silo stops; the agent goes on reporting what it remembers.
        var status = new MachineStatus("m-drained", fixture.Cluster.Primary!.SiloAddress.ToParsableString(), "test", FleetProtocol.Version,
            4, 0.25, 8000, 6000, 2, 1, true, "10.0.100", [], [], DateTimeOffset.UtcNow, Draining: true);
        var machine = Grains.GetGrain<IMachineGrain>("m-drained");
        Assert.True(await machine.Report(status));
        await machine.SetDrain(false);
        Assert.False(await machine.Report(status)); // the owner's word counts, not a report that was under way

        var undrained = Grains.GetGrain<IMachineGrain>("m-undrained");
        await undrained.SetDrain(false);
        Assert.False(await undrained.Report(status with { Name = "m-undrained" }));
    }
}
