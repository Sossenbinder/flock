# Aspire.Hosting.Testing on the fleet

The tests start the AppHost
themselves with `DistributedApplicationTestingBuilder` (Aspire 13.4.6): each test class's fixture gets its own Postgres
with its own database on a random port, removed when the class ends. The plan (3 shards, one per class) only adds
`"requires": ["docker"]`; there is no `environment`. flock needs nothing special for it: a shard is `dotnet test` with
a filter, and whatever the tests start, they start on the machine that runs the shard. CI builds the sample.

Per-shard resources (this sample) or a warm environment (`samples/aspire-env`, plan `environment`):

| | Aspire.Hosting.Testing in the tests | Warm environment |
| --- | --- | --- |
| Isolation | Complete: own containers per test class | Shared per machine; each shard must isolate itself (its own database, from `FLOCK_SHARD_ID`) |
| Cost per shard | Container start every time (Postgres about 8 s here; Neo4j Enterprise or Keycloak far more) | Nothing after the first run (NEXT's environment was reused within a second of joining in run 2 of the rehearsal) |
| Docker per machine | slots × classes running at once × containers per AppHost, plus one DCP per AppHost | One set per machine and repository |
| Fixed host ports, container names, `Persistent` lifetime in the test AppHost | Break as soon as two shards run on one machine: keep them out of a test AppHost | Fine, with the agent's name in the container name (`FLOCK_AGENT`) |
| Fits | Small, fast resources; tests that change server state | Heavy resources that start slowly (NEXT's Postgres and Neo4j) |

Docker contention: every slot is a separate `dotnet test`, and xUnit runs test classes in parallel inside it, so a
machine with 2 slots and 3 classes per shard can start 6 AppHosts and 6 Postgres at once. Size `slots` for that, not
only for CPU, or limit class parallelism in the test project (`xunit.runner.json`, `maxParallelThreads`). A machine
gets each image once, from another machine of the fleet or from the registry; give the first run time for that (the fixture here waits
up to 3 minutes).

**Agents that share a Docker daemon** (containers that mount the host's socket, a dev container next to the host) must also share a
PID namespace: Aspire's DCP deletes session networks whose creator process it cannot see, so two of them delete each other's
networks, and the tests fail with "network … not found" after minutes. Real machines each have their own daemon.
