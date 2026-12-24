# Fleet mode: plan (draft, before review)

Status: draft written before building; a review section and the reconciled decisions follow at the end.

## Components

All in `src/Flock` (one tool, one package). Orleans 10.4.x (latest stable on NuGet on 2026-12-19).

- `flock fleet init|cert|status`: certificate authority and node certificates; cluster status.
- `flock agent`: one Orleans silo per machine plus a worker loop that pulls shards.
- `flock test --fleet`: an Orleans client; serves the snapshot over git smart HTTP and receives TRX files over
  HTTPS on one Kestrel port; streams run events into the usual `events.jsonl`.
- SSH mode (`hosts.json`) unchanged. The host-side code (`Remote` with a local host, `RemoteHostExecutor`,
  `WarmEnvironment`) is reused by the agent, which runs it against its own machine.

## Grains

- `MachineGrain` (key: machine name). The agent reports every ~2 s: CPU count (cgroup-aware), CPU load (cgroup
  `cpu.stat` against `cpu.max` in a container, `/proc/stat` on a bare host), free memory, slots and busy slots,
  docker and dotnet availability, warm environments, agent version, silo address. Soft state: an agent re-reports
  after any reactivation.
- `FleetGrain` (singleton): the list of machines and of active runs. Agents discover runs here.
- `RunGrain` (key: run id): owns the queue. Persistent state (grain storage) written before every reply that
  changes it, so the run survives the death of the silo that hosts it. Pure logic in `RunQueue` (no Orleans),
  unit-tested; grain tests on `TestCluster`.
  - `Start(spec)`, `Join(machine, silo)`, `Prepared`, `PrepareFailed`, `Take(machine, silo, slot)` → lease or
    nothing, `Renew(lease)` → continue/cancel, `Complete(lease, report)`, `Cancel()`, `GetEvents(since)`,
    `GetResult()`.
  - Queue rules as today: longest estimate first; a failed or timed-out attempt is retried once, at the front of the
    queue, avoiding the machine it failed on while another machine is in the run; a retry runs only the failed tests
    when the TRX lists them (the agent computes the list with `Retry.FailedTests`, it has the TRX).
  - Failover: a grain timer checks `IClusterMembershipService.CurrentSnapshot` every 2 s; leases held by a silo in
    status `Dead` go back to the queue (outcome `hostLost`, no retry used), the machine leaves the run
    (`hostDropped`). A lease not renewed for 90 s is treated the same way (wedged agent).
  - The client polls `GetEvents` (long poll); that also keeps the grain active and is its liveness signal for the
    client: no poll for 120 s cancels the run.
- No shard grain. A shard attempt runs where the worktree and build are, so it is a lease in the run's state, not a
  grain activation.

## Placement

Pull, not push: an agent with a free slot asks its runs for work. Resource awareness on the agent side: it does not
pull while free memory is below a floor, and it delays each pull in proportion to its CPU load above 50 %, so idle
machines win the race for the next shard and a loaded machine still helps when the others are busy.
`[ResourceOptimizedPlacement]` on `RunGrain` (and `FleetGrain`), so the coordinator activates on the least loaded
silo; verify which statistics Orleans 10.4 feeds it and whether it can use the machine-level numbers.

## Membership: Redis

`Microsoft.Orleans.Clustering.Redis` + `Microsoft.Orleans.Persistence.Redis`: one small container on an always-on
machine serves membership and the run state; no schema scripts (ADO.NET needs the Orleans SQL scripts run first).
Redis with AOF persistence, so a restart keeps the membership table and run state. Mutual TLS with the fleet CA.

## Code transfer

The client serves its own repository read-only over git smart HTTP (`git upload-pack --stateless-rpc`, v0
protocol, `uploadpack.allowAnySHA1InWant` so the unreferenced snapshot commit can be fetched by SHA). Agents run
`git fetch <url> <sha>:refs/flock/<runId>` into their mirror and keep `refs/flock/last` so the next negotiation has
a base: the second run sends only the new objects. The client counts the bytes of each `git-upload-pack` response
per agent (identified by its client certificate) and emits a `codeTransferred` event. TRX files come back by
`PUT /runs/<runId>/results/<machine>/<file>` on the same port.

## Security

`flock fleet init` creates a fleet CA (ECDSA P-256); `flock fleet cert <name> --san ...` issues node
certificates. Every connection requires a certificate chained to the fleet CA: silo-to-silo and client-to-gateway
(Orleans `UseTls`, mutual), the git/results endpoint (Kestrel, client certificate required), Redis (TLS with
`tls-auth-clients yes`). Certificates and keys never enter git (`.gitignore`).

## Simulated cluster (`sandbox/fleet/`)

Aspire AppHost: Redis (TLS) + `agent-1/2/3` with different `--cpus` and `--memory` + a client, all from one image
(SDK 10, git, docker CLI). Agents mount the host Docker socket and use the host network: Testcontainers and Aspire
publish container ports on the host, and from a host-network container `localhost` is the host
(`TESTCONTAINERS_HOST_OVERRIDE=localhost`). Each agent has its own silo/gateway ports and its own `FLOCK_HOME`. As
three agents share one Docker daemon, fixed container names would collide: agents export `FLOCK_AGENT` to the
AppHost, and an AppHost that names its containers can add it. `sandbox/fleet/node.sh start|kill|pause|unpause|load`
makes the scenarios repeatable.

## Review (Fable) and reconciled decisions

A Fable subagent reviewed the draft above against the code and the Orleans 10.4.2 binaries. Taken over:

| Review point | Decision |
| --- | --- |
| A silo that finds itself declared dead stops itself (`KillMyselfLocally`); nothing restarts it. | `flock agent` supervises its silo: when the host stops without being asked to, the agent kills its shard jobs and starts a new silo (new generation) after a short delay. |
| A failed `Renew` call must not kill the job; only an explicit "no" does. | Renew failures are retried; the agent gives up (kills the job, releases the worktree) only after the coordinator has been unreachable for 3 min (orphan timeout). |
| `ResourceOptimizedPlacement` sees only the silo process (`System.Runtime` `cpu-usage`, GC memory). | Verified by decompiling `EnvironmentStatisticsProvider`. The agent registers its own `IEnvironmentStatisticsProvider` fed by the machine/cgroup sampler; placement is used for the run and fleet grains only. |
| Fetching an unreferenced SHA needs protocol v2 (or `allowAnySHA1InWant` on v0); gzip and chunked request bodies. | Serve through `git http-backend` (CGI) with `GIT_PROTOCOL` passed through, `uploadpack.allowAnySHA1InWant` for v0 clients, `--no-tags` on the agent; `refs/flock/last` updated only after a successful fetch. |
| `TlsOptions.ClientCertificateMode` defaults to `AllowCertificate`; without a validation callback a private CA fails. | `RequireCertificate` on both modes, and a callback that builds the chain against the fleet CA only. Never `AllowAnyRemoteCertificate`. |
| Silos of different flock versions in one cluster can activate a grain with the wrong code. | The fleet protocol version is part of the Orleans `ClusterId` (`<clusterId>-p<N>`), so incompatible builds form separate clusters; within one protocol, `Join` still records the agent's build in `hostJoined`. |
| Sandbox: bind mounts from inside agents resolve on the host; machine name must not come from the hostname; PIDs repeat across PID namespaces (purge matches by creator PID). | Agent state lives at the same absolute path on host and in container; names come from `FLOCK_AGENT`; agents run with the host PID namespace so creator PIDs stay unique. |
| Redis: no `EntryExpiry` on the membership table; AOF plus a volume; use a plain container, not `AddRedis` (Aspire adds its own TLS/password). | Adopted. |
| No agents left. | The client fails the run after `--agent-wait` (default 120 s) with no machine in it and shards queued. |
| TestCluster tests in their own project. | `tests/Flock.Fleet.Tests`, so `tests/Flock.Tests` stays fast and untouched. |
| Scenario: kill the agent that hosts the run grain. | Added to the scenario list. |

Where I disagreed:

- **Events stay in the persisted run state** rather than an in-memory ring with epochs. A run has a few hundred events of a few hundred bytes each; keeping them persisted means a coordinator that moves to another silo resumes the client's stream exactly where it stopped, with no snapshot/epoch protocol. Cost: every state write carries the event list (tens to a few hundred KB per write for large plans). Revisit if plans grow to thousands of shards.
- **Per-lease `Renew` instead of one machine heartbeat.** Lease ids are unique per grant and a `Take` whose reply is lost leaves a lease nobody renews, which expires after the lease timeout (60 s). Simpler, and the window is bounded.
- **The avoid-the-failed-machine rule stays as in SSH mode** (wait for another machine while one is in the run) so both modes behave the same; it is already listed under known limits.

## Second review (Fable, on the built code)

After the scenarios passed, a second Fable review read the code for failure paths the scenarios had not hit. All
findings were adopted except one; each fix has a test in `tests/Flock.Fleet.Tests`:

| Finding | Fix |
| --- | --- |
| A renewal that failed just as an attempt ended faulted the renew task; the slot loop died and the result was never reported | Renewals run until `Complete` returns and never throw; slot loops log and continue on unexpected errors; failed run tasks are logged |
| A drained machine (or one whose slots all stopped) still counted as in the run, so retries waited for it and the client never gave up | Draining agents join nothing and leave their runs; every agent calls `Leave` when done with a run |
| A failed non-conflict write left memory ahead of storage; the client could spin on an empty page forever | Any failed write reloads the state before rethrowing; `GetEvents` waits on the persisted watermark |
| A stale activation could refuse a lease another activation granted | `Renew` and `Complete` re-read storage before saying no; reloads keep known renewal times |
| Lost-attempt requeues were unbounded | Three lost attempts make the last one final |
| `Start`, `Collect` and the registry update were not retried | Client retries both; the run grain retries unregistering from its timer |
| The client cut the agent wait to 15 s even when machines were only lost (and rejoining) | The shortcut applies only when no machine was lost |
| Agent-supplied TRX names used as paths unchecked on the client | Checked against the safe-name pattern |

Not changed: a slot is held while its `Take` call is in flight (15 s at worst during a failover). It only matters with
several concurrent runs on one machine.
