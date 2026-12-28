# Architecture

For whoever changes flock. Using it: [fleet.md](fleet.md), [ssh-hosts.md](ssh-hosts.md).

- [The pieces](#the-pieces)
- [A fleet run](#a-fleet-run): grains, a run step by step, failover
- [Code, packages and images](#code-packages-and-images): what travels, and how it stays out of the way
- [On an agent machine](#on-an-agent-machine): builds, tools, cleaning up
- [Setting machines up](#setting-machines-up)
- [Decisions](#decisions): what was chosen, and what was turned down
- [Measurements](#measurements)
- [Known weak spots](#known-weak-spots)

## The pieces

| | Code | Does |
| --- | --- | --- |
| Snapshot | `Snapshot.cs` | the working tree, byte for byte, as a commit that no branch points to; index, HEAD and stash stay as they are |
| Plan | `AutoPlan.cs`, `TestProjectFinder.cs`, `TimingStore.cs`, `Plan.cs` | test projects, target frameworks, and shards by the times of earlier runs (`.flock/timings.json`) |
| Local and SSH mode | `TestRun.cs`, `Scheduler.cs`, `RemoteHostExecutor.cs`, `Remote.cs` | one queue in the client; each host gets the commit by `git push`, builds in a worktree of its own and runs shards as supervised jobs |
| Fleet mode | `Fleet/` | the same host-side code inside an agent (an Orleans silo) per machine; the queue is a grain |
| Test platforms | `TestingPlatform.cs` | VSTest, or Microsoft.Testing.Platform with the filter syntax of each framework |
| Warm environment | `WarmEnv.cs` | an Aspire AppHost that stays up between runs ([warm-env.md](warm-env.md)) |
| Results and UI | `Results.cs`, `Events.cs`, `Ui/` | TRX files, `events.jsonl` ([events.md](events.md)), the web UI ([ui.md](ui.md)) |

A shard is one `dotnet test` with a filter. That is the whole contract with a repository: no package to reference, no
attribute, no change to the tests.

## A fleet run

```
 laptop (client)                        Redis (always-on machine)              desktop / server (agents)
 ───────────────                        ─────────────────────────              ─────────────────────────
 flock test --fleet                     membership table (Orleans)             flock agent = Orleans silo
  ├ Orleans client ── gateway (mTLS) ─▶ run + fleet grain state       ◀────── ├ MachineGrain (its own, local)
  │   Put: files no machine has ─────────────────────────────────────────────▶├ ContentGrain (its own store,
  │   Read: TRX results ◀─────────────────────────────────────────────────────│   ~/.flock/store; peers copy
  │   (every connection goes out from the laptop; it listens on none)          │   from each other: CopyFrom)
  └ events.jsonl ─▶ flock ui                                                   ├ RunGrain / FleetGrain (wherever
                                                                               │   placement puts them)
                                                                               ├ worker: pull shards, run them with
                                                                               │   the SSH mode's host-side code
                                                                               └ warm Aspire environment (as before)
```

**Grains** (`src/Flock/Fleet/Grains.cs`):

| Grain | Key | Placement | State | Role |
| --- | --- | --- | --- | --- |
| `MachineGrain` | machine name | prefer-local (lives on its machine's silo, dies with it) | soft: last status, drain flag (seeded by the agent's report) | the agent reports every 2 s: CPUs (cgroup-aware), CPU load, free memory, slots, busy slots, docker, dotnet, warm environments, runs; answers whether to drain |
| `FleetGrain` | `fleet` | resource-optimized | active runs persisted; machine statuses soft | registry: agents find runs here, `flock fleet status` reads it |
| `RunGrain` | run id | resource-optimized | persisted on every change: queue, leases, machines, attempts, events | owns the run's queue and its rules; failover |
| `ContentGrain` | machine name | on that machine's silo only (`OnMachine` filter on the silo name; fails when the machine is down) | none: a front for the machine's content store on disk | takes and serves blobs in chunks, copies from a peer (`src/Flock/Fleet/Content/`) |

There is no shard grain. A shard attempt has to run where the worktree, the build and the warm environment are, so it is a
lease in the run's state rather than a grain activation that placement could put anywhere.

**A run, step by step:**

1. The client snapshots the working tree (as in SSH mode), lists the snapshot's files as a manifest (path, mode, git blob id,
   size), connects to the fleet, and calls `RunGrain.Start` with the plan, commit, envKey and the manifest's id. The run
   registers with the `FleetGrain`.
2. Every agent polls the `FleetGrain` every 2 s, finds the run, and calls `Join`. As each machine joins, the client asks its
   `ContentGrain` which blobs it lacks. It has the machine copy from a peer what a peer already has, waits for what it is
   sending another machine right now, and sends the rest itself, so each blob leaves the laptop once per run ([Code and
   results](#code-packages-and-images)). The agent locks a worktree, waits until the manifest and its blobs are in its store,
   and writes into the worktree only the files that changed. Then it builds and brings up the warm environment with the same
   `RemoteHostExecutor` and `WarmEnvironment` code as SSH mode.
3. Each free slot calls `Take`. It gets a lease (the longest shard first) or "nothing now" or "done". The last shards are left
   to the machines with the fewest, for up to 8 s. The agent renews the
   lease every 5 s while the attempt runs, puts the TRX into its store, then calls `Complete` with the outcome, the TRX's id
   and, when the TRX names them, the failed tests. The client reads the TRX from that machine's `ContentGrain`.
4. The run grain decides about retries exactly like the SSH scheduler. A failed or timed-out attempt is retried once, at the
   front of the queue, on a different machine while another one is in the run, and only the failed tests are rerun when
   known. An attempt lost with its machine goes back unchanged and does not use up the retry.
5. The client long-polls `GetEvents`. It turns queued/started/finished entries into the same `RunRecorder` calls the SSH
   scheduler makes and writes the agents' build and environment events as they are, so events.jsonl looks the same in both
   modes. At the end it calls `Collect` and prints the usual table, `class-timings.json` and `summary.json`.

**Failover:**

| What happens | How the run notices | What it does |
| --- | --- | --- |
| A machine dies (kill, crash, power) | Orleans declares its silo `Dead` in the membership table; the run grain checks the membership snapshot every 2 s | Its attempts go back to the queue (`hostLost`, no retry used); the machine leaves the run (`hostDropped`) |
| A machine freezes (paused container, suspended laptop) | Same, once probes fail (connection-liveness suppression is off, see [Failure detection](#coordination)) | Same. When it wakes up, its silo learns it is dead, the agent kills its attempts and starts itself anew |
| An agent restarts quickly (before Orleans noticed) | `Join` from the same machine with a new silo address | The old silo's attempts are lost at once |
| An agent stops gracefully (Ctrl-C, `docker stop`) | It reports its attempts as ended without a verdict | Requeued at once, like lost ones |
| An agent is wedged but alive | Its lease is not renewed for 60 s | Requeued |
| A machine is drained (`flock fleet drain`) or is done with a run | The agent calls `Leave` | It no longer counts as in the run (retries stop waiting for it); anything it still held is requeued |
| A shard keeps taking its machine down | Its third lost attempt | Final (`hostLost`), not requeued forever |
| The silo hosting the run grain dies | The next call from an agent or the client activates the grain elsewhere, from Redis | Nothing is lost: state is written before every reply that changed it. A `coordinatorActivated` event says where it went |
| The dead silo comes back with a stale activation | Its writes, or the new activation's, fail on the storage ETag | The loser reloads the stored state and re-applies its operation, so it lands exactly once. Before answering "unknown lease" an activation re-reads storage. Clients only ever see persisted events |
| A write to Redis fails for another reason | The write throws | The grain reloads the stored state, so memory never runs ahead of storage, and the caller retries |
| The client dies | No `GetEvents` for 120 s | The run is cancelled; agents kill their attempts at the next renewal |
| The coordinator is unreachable from an agent | Calls fail; a failed renewal is not a "no" | After 3 min the agent kills the attempt and leaves the run |
| The store loses its data | The coordinator finds no such run | The client ends the run, red, and says so. An agent whose member list no longer has everyone it knows to be alive joins anew within about a minute |
| No agent is left in the run | The client sees no machine in it | Gives up after `--agent-wait` (120 s), or after 15 s when every online agent has already been in the run and left |

## Code, packages and images

SSH mode pushes with git and checks out. A fleet run sends everything over the cluster's own connections, by content; the
laptop listens on no port and needs no SSH for a run.

**Code.** The client lists the snapshot's files (`git ls-tree`): path, mode, git blob id, size. The blob id is the content
id: the laptop has it for free, and an agent checks it without git. Each machine keeps `<flock home>/store/objects/`, one
file per blob, shared by all repositories there. As a machine joins, the client asks what it lacks, has it copy from a peer
what a peer has, and sends the rest itself (from `git cat-file`, never from the working tree). So a blob leaves the laptop
once per run, however many machines there are.

**Worktree** (`Content/Worktree.cs`). Written from the manifest, only where it changed: a file nobody touched since flock
wrote it (same id, size and timestamp in `wt-N.state`) keeps its timestamp, so builds stay incremental. Once everything is
built, the agent notes which files are there; the next run deletes what tests have left behind since. Build output,
`node_modules` and directories with a leading dot stay. Symlinks are never written through.

A build that was killed can leave output that the next one takes for finished: NuGet writes the packages of a project first and
that they are up to date afterwards, and MSBuild goes by timestamps. So writing the files and every build leave a mark next to the worktree
(`wt-N.unfinished.*`) that goes when they end; it also stays when a tool that the build starts was killed or failed. A worktree
that has one when the next run starts, or when the same run builds again, or a file from the future after
the clock was set back, is deleted as a whole (`Remote.StartWorktreeAsync`, in both modes).

**Results.** An agent puts each TRX into its store and reports the id; the client reads it from there into
`.flock/runs/<run>/<machine>/`. All that comes from the agent is a hex id and a plain file name.

**NuGet packages and Playwright browsers** (`Content/PackageShare.cs`, `ToolShare.cs`). After a build, an agent offers the
package folders the repository used, as hard links into its store. A machine about to build the same repository copies the
folders it lacks and installs each one whole; a folder that exists is never touched. Restore then downloads only what no peer
had. A required browser comes the same way. Nothing else of a peer's home is ever offered.

**Docker images** (`Content/ImageShare.cs`). While in a run, an agent notes from `docker events` the images of containers
that Testcontainers or Aspire start. A machine that joins streams what it lacks from a peer's `docker save` into its own
`docker load`.

- Only images from a registry are offered, never one built on that machine: elsewhere it would be somebody's old build under
  a current name.
- Not offered: `latest`, tags of which peers have different versions, images named by digest, images of a registry on
  `localhost`. The tests pull those.
- An image that exists under the name is never replaced.
- Code, packages and the build do not wait for images; the warm environment and the first shard do, for at most five minutes.
  If the run ends first, the copy goes on in the background.

**Bulk data gives way** (`Content/Pace.cs`). Orleans has one connection between two machines and sends in order, so a
membership probe waits behind everything queued before it, and three probes missed at 3 s each make a healthy machine count
as dead. Each lane of a transfer therefore asks for as much as a quarter of a second carries (32 KiB to 1 MiB).

## On an agent machine

**Builds.** Every run snapshots a new commit, and the SDK stamps the commit into every assembly, so the whole graph would
recompile although no file changed. flock builds with `IncludeSourceRevisionInInformationalVersion=false` and
`EnableSourceControlManagerQueries=false` (`RemoteHostExecutor.BuildProperties`): one large project took 61 s to build after
an identical checkout, and 2 s with them. Code analyzers are off (`RunAnalyzers=false`; source generators run): with them,
compiling Polly's core tests from nothing took 95 to 112 s of CPU time, without them 34 to 36 s. A project that does not build fails its own shards only; another machine may still
run them.

**Which shard where.** A slot asks for work only when at least half of its share of the CPU and 768 MB of memory are free. A
machine kept busy by something else leaves the shard to one with more room, for at most 30 s; alone in a run it never waits.
Load comes from the cgroup in a container, else from `/proc`.

**Required tools.** A plan can name what its shards need (`requires`, [plan-schema.md](plan-schema.md)). An agent says which
it lacks, and the run grain gives it no shard that needs one. Playwright's browser needs no root, so an agent installs it
itself; everything else is printed by `flock fleet doctor`. A browser whose shared libraries are missing counts as missing.

**Transient machines.** `"transient": true` becomes silo metadata; a placement filter (`StablePlacement.cs`) keeps the run
and fleet grains off those machines while another one is online. Orleans' own metadata filter would prefer silos like the
*calling* one, which is the wrong machine.

**Cleaning up** (`Housekeeping.cs`), at most hourly: runs and environment builds after 14 days, store blobs after a day
without use, image lists after 30 days.

**Keep the flock home outside any repository.** `dotnet test` looks for `global.json` in parent directories.

**The service** is a systemd user unit; `flock agent` runs the same in the foreground. Orleans' fatal-error handler would end
the process when a silo learns it was declared dead; the agent stops the silo instead and then
replaces its own process image (`execv`, `ProcessImage.cs`), so a machine that slept rejoins by itself, under the same process id.
A new silo in the old process is not enough: Orleans' stopped one went on retrying in the background.

## Setting machines up

`flock fleet init` creates the certificate authority on the laptop and, with `--store-ssh`, a Redis with mutual TLS on the
always-on machine. `flock fleet add-machine` then, over SSH and without sudo: looks at the machine; issues its certificate;
installs a .NET SDK into `~/.dotnet` when none fits; copies the running flock there; writes `fleet.json`; swaps the build
while the agent is stopped; starts the agent as a user service; and waits until it is online.

- **Root steps are printed, not run**, all at once and as one `ssh -t` line. They differ per distribution and are the machine
  owner's call.
- **Running it again changes only what an option names.** Options as the whole truth would reset hand-tuned machines on every
  update.
- **The client updates agents; agents never pull code.** The machine that holds the CA has the SSH access anyway, and pulling
  would need a trust decision about code that arrives that way. An agent busy with somebody's run is left alone.
- **`doctor` reads, never writes.**

When no agent shows up, the client reads the membership tables of every fleet protocol directly from Redis, so it can say
why: agents that speak another protocol, a store it cannot reach, a certificate the store rejects, or nobody there and who
was last.

## Decisions

### Planning

- **flock plans by itself.** A hook that runs the repository's own planner was considered; every repository would then need
  one. flock finds test projects by evaluating them and splits by test class from TRX times it collects anyway.
- **Split by class, plus a remainder shard.** The listed shards name classes; the last one runs everything they do not name,
  so a class added since still runs. Method lists would need test discovery (a build) on the client and would miss new tests.
  Classes whose names contain one another stay together, because VSTest's `~` matches substrings.
- **Shard size from measured wall time, not from the sum of test times.** xUnit runs classes in parallel: one project sums
  6,196 s of class time and takes about 430 s. Each run records wall time against class time held; the plan fits start-up
  plus rate to that, over the shards of several runs: one run's are often all of one length, which does not tell the two
  apart.
- **A short suite gets as many shards as end soonest.** The plan is played through for the machines there are, with every
  shard paying its start-up; the finest split within a tenth of the best time wins, because small shards suit machines of
  different speed.
- **One `dotnet build` for all test projects**, from a generated project outside the repository that restores and builds them
  like a solution would. Polly's ten (five projects, two frameworks) took 40 to 50 s one by one with nothing to compile, and
  8 s together. When that build fails, they are built one by one, so one broken project fails only its own shards.
- **The mode follows from what answers**, and the first line says which and why; `--fleet`, `--ssh`, `--local` force one.

### Coordination

- **Orleans, inside the one tool.** Membership, failover and typed calls between machines, without a server of its own. A
  separate agent package would only add a version to keep in step.
- **Pull, not push.** Agents ask when a slot is free. That gives work stealing, lets late joiners take part, and keeps the
  decision where the load figures are fresh.
- **No shard grain.** An attempt has to run where the worktree and the build are, which placement cannot choose. It is a
  lease in the run grain's state, written to Redis before every reply that changed it; failover is "activate elsewhere and
  read".
- **ETag conflicts: reload and apply again.** A paused silo can process calls queued for it after it wakes and before it
  learns that it is dead, so two activations can exist for a moment. Whichever write loses reloads.
- **Events live in the run's state and the client long-polls.** A coordinator that moved continues the client's stream
  exactly. Orleans streams would need a queue provider; observers do not survive a move.
- **Redis** for membership and state: one small container without a schema. ADO.NET would need a database and Orleans'
  scripts.
- **Failure detection is quick.** Three missed probes of 3 s; Orleans' connection-liveness check is off, because it kept a
  paused machine "alive" for 36 s. At home a silent machine is most likely asleep, and a false positive costs one shard that
  runs again. A killed machine was declared dead after 3 to 6 s, a paused one after 6 to 11 s.
- **The protocol version is part of the Orleans cluster id.** Builds that cannot talk to each other form separate clusters.
  Any change to the grains or the queue rules raises it (`FleetProtocol.Version`); additive fields do not.
- **A drain is a file on the machine**, so it survives a restart.

### Transfer

- **Files as they are on disk.** `git add` changes some: line endings, Git LFS, filters. Tests on this machine would then see
  other files than a plain `dotnet test`. So those are staged a second time without conversion, and flock's mirrors switch it off
  for the checkout (`info/attributes`).
- **Whole files by git blob id**, not deltas inside files. The large files of a repository rarely change; its sources are
  small.
- **Images are not kept in the content store**: that would hold each one twice on both machines. A registry mirror would need
  the Docker daemon's configuration changed everywhere.
- **Turned down, with numbers:** *one machine builds and the others fetch `bin/`*: `obj/` holds absolute paths, so copied
  output is rebuilt or wrong. *Fewer Orleans calls*: a warm 11-minute run moves about 4.5 MiB per agent. *Fixed small pieces
  instead of pacing*: wastes a gigabit LAN.

### Trust

- **Mutual TLS everywhere, one private CA**, whose key stays on the laptop. The system trust store plays no part. Host names
  are not checked between silos, since home addresses change; the certificate decides. What that protects and what not:
  [SECURITY.md](../SECURITY.md).
- **`FLOCK_AGENT` is the one variable an AppHost may have to know**, when agents share a Docker daemon
  ([warm-env.md](warm-env.md)).

## Measurements

All from one laptop with 24 threads, and agents in containers limited to 2 to 8 CPUs on it, so they show costs, not what your
machines will do. The large repository is a private .NET solution with about 5,900 tests, 4,972 files (322 MiB) and an Aspire
environment with two databases.

| | |
| --- | --- |
| Code to the first machine / from there to the second | 322 MiB in 2.4 s / 3.8 s |
| One changed line, two machines | 1.1 MiB from the laptop (mostly the file list); only the changed project recompiles |
| A new machine beside one that has run it | NuGet from the internet 0.8 MiB instead of 3.9 GiB |
| Idle traffic of a warm run | about 7 KB/s per agent |
| A link limited to 20 Mbit/s, packages and images copied at once | ping at the 95th percentile 245 ms, nobody dropped out |
| Coordinator's machine killed | another continues after 5 to 9 s |

## Known weak spots

- **One store.** While the machine with Redis is down, no fleet run can start and nobody is declared dead.
- **Mixed builds within one protocol share grains**: a run grain runs the code of whichever agent hosts it.
- **Orleans internals.** `EnvironmentStatistics` has only an internal constructor in 10.4.2, so it is built through
  `[UnsafeAccessor]`; an upgrade can break that, loudly, at the first placement. The placement filter API is marked
  experimental (ORLEANSEXP004).
- **Clock skew above two minutes** makes the diagnostics show live agents as gone.
- **Aspire's DCP deletes the networks of sessions it cannot see**, so agents that share a Docker daemon need one PID
  namespace.
- **A coordinator outage of more than three minutes** is covered by unit tests only.
