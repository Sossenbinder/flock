# Fleet mode: how it works and why

For whoever changes flock. Using it: [fleet.md](fleet.md). What was measured, round by round:
[history/fleet-rounds.md](history/fleet-rounds.md).

- [Architecture](#architecture): grains, a run step by step, failover
- [Code and results](#code-and-results): content stores over the cluster
- [Networking](#networking): packages, browsers and Docker images from peers, and keeping bulk data out of the way
- [On an agent machine](#on-an-agent-machine): worktrees, builds, tools, placement, housekeeping, the service
- [Setting machines up](#setting-machines-up)
- [Decisions](#decisions)
- [Risks](#risks)
- [Kubernetes later](#kubernetes-later)

## Architecture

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

There is no shard grain. A shard attempt has to run where the worktree, the build and the warm environment are, so
it is a lease in the run's state rather than a grain activation that placement could put anywhere.

**A run, step by step:**

1. The client snapshots the working tree (as in SSH mode), lists the snapshot's files as a manifest (path, mode, git
   blob id, size), connects to the fleet, and calls `RunGrain.Start` with the plan, commit, envKey and the manifest's
   id. The run registers with the `FleetGrain`.
2. Every agent polls the `FleetGrain` every 2 s, finds the run, and calls `Join`. As each machine joins, the client asks
   its `ContentGrain` which blobs it lacks. It has the machine copy from a peer what a peer already has, waits for
   what it is sending another machine right now, and sends the rest itself, so each blob leaves the laptop once per
   run ([Code and results](#code-and-results)). The agent locks a worktree, waits until the manifest and its blobs are in its store,
   and writes into the worktree only the files that changed. Then it builds and brings up the warm environment with
   the same `RemoteHostExecutor` and `WarmEnvironment` code as SSH mode.
3. Each free slot calls `Take`. It gets a lease (the longest shard first) or "nothing now" or "done". The agent
   renews the lease every 5 s while the attempt runs, puts the TRX into its store, then calls `Complete` with the
   outcome, the TRX's id and, when the TRX names them, the failed tests. The client reads the TRX from that machine's
   `ContentGrain`.
4. The run grain decides about retries exactly like the SSH scheduler. A failed or timed-out attempt is retried
   once, at the front of the queue, on a different machine while another one is in the run, and only the failed
   tests are rerun when known. An attempt lost with its machine goes back unchanged and does not use up the retry.
5. The client long-polls `GetEvents`. It turns queued/started/finished entries into the same `RunRecorder` calls
   the SSH scheduler makes and writes the agents' build and environment events as they are, so events.jsonl looks
   the same in both modes. At the end it calls `Collect` and prints the usual table, `class-timings.json` and
   `summary.json`.

**Failover:**

| What happens | How the run notices | What it does |
| --- | --- | --- |
| A machine dies (kill, crash, power) | Orleans declares its silo `Dead` in the membership table; the run grain checks the membership snapshot every 2 s | Its attempts go back to the queue (`hostLost`, no retry used); the machine leaves the run (`hostDropped`) |
| A machine freezes (paused container, suspended laptop) | Same, once probes fail (connection-liveness suppression is off, decision 7) | Same. When it wakes up, its silo learns it is dead, the agent kills its attempts and starts a new silo |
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
| No agent is left in the run | The client sees no machine in it | Gives up after `--agent-wait` (120 s), or after 15 s when every online agent has already been in the run and left |

## Code and results

Code and results travel over the cluster's own connections, as content-addressed deltas. (Before fleet protocol 5 this
was git: an HTTPS port on the laptop, or a push over SSH. The old flags and keys, `--push`, `--client-port` and
`"transfer"`, are ignored with a note.)

- **Manifest.** The client lists the snapshot commit's files (`git ls-tree`): path, mode (file, executable,
  symlink), git blob id and size. The blob id is the content id: the laptop has it for free, an agent checks it
  without git (SHA-1 of `blob <length>\0` + bytes). The manifest is a blob of its own; the run spec carries only its id.
- **Store.** Each agent machine keeps `<flock home>/store/objects/ab/cdef…`, one file per blob, shared by every
  repository and worktree on that machine. A blob arrives in order, chunk by chunk, into `tmp/`, and enters the store
  only when its id checks out.
- **ContentGrain.** One per machine (key: machine name), placed only on that machine's silo by a placement filter on
  the silo name; with the machine down there is no candidate and the call fails instead of landing in someone else's
  store. It answers `Missing`, `Put` and `Read` (chunks of up to 1 MiB, Brotli at quality 1 when that saves an eighth),
  and `CopyFrom(peer)`, which copies blobs from another machine's grain for up to 20 s per call and resumes a blob it
  had to stop in.
- **Who sends what.** As each machine joins, the client asks it what it lacks. Round by round, it has the machine
  copy from a peer what a peer already has, waits for what the client is sending another machine right now, and sends
  the rest itself (three lanes, from `git cat-file --batch` on the snapshot, never from the working tree). So each
  blob leaves the laptop once per run, however many machines there are; a desktop that joins late takes its code
  from the server.
- **Worktree.** The agent waits until the manifest and every blob are in its store (giving up after 5 minutes without a byte
  arriving), then writes `wt-N` from it. A file unchanged since flock wrote it (same id, size and timestamp, recorded in
  `wt-N.state`) is left alone, so builds stay incremental; one a test changed is put back; a path that left the manifest is
  deleted. Once built, the agent notes which files are there (`wt-N.built`); the next run deletes whatever tests left behind
  since (NEXT's Cloud.Tests left several GB of video per run). Build output, `node_modules` and directories with a leading
  dot stay. Symlinks are never written through. A worktree git made (before protocol 5) is migrated on its first run: its
  tracked files are compared by content, so nothing is rebuilt, and its `.git` link is removed (`mirror.git` stays for SSH
  mode).
- **Results.** The agent puts each TRX into its store and reports its id; the client reads it from that machine's
  grain into `.flock/runs/<run>/<machine>/`. The only thing that comes from the agent is a hex id and a plain file name.
- **Store collection.** At most hourly, after a worktree is written, blobs that no worktree holds and that nobody
  used for a day are deleted. Deleting the store by hand is safe, also while the agent runs.

The laptop listens on no port and needs no SSH for a run: every connection it makes goes out (Redis, the gateway).
SSH stays for `add-machine`, `update` and `doctor`. SSH mode (hosts.json) still pushes with git and checks out.

## Networking

A warm or daily run barely touches the network (NEXT: about 7 KB/s per agent, plus the changed files). The cost is a new
or wiped machine: NuGet packages (3.9 GB for NEXT), Docker images (about 1 GB on the wire) and a browser. So a machine
gets these from a peer that has them before it goes to the internet. Every run reports the numbers per machine (`prepared:`
and the traffic lines); `flock fleet traffic` shows any interval.

**NuGet packages and Playwright browsers.** After an agent built a repository, it records the package folders the repository used (the
libraries and download dependencies of every `obj/project.assets.json`, plus folders that appeared during its builds,
which covers MSBuild SDK packages) and offers them as a manifest whose blobs are hard links into its content store, so
the offer costs no disk. A machine about to build the same repository asks its online peers, copies the folders it
lacks (4 parallel lanes, 20 s calls that resume) and installs each one whole: built in a temporary folder next to its
place, then moved there; a folder that exists, complete or not, is never touched (a restore may be writing it). Restore
then downloads only what no peer had. A required Playwright browser (`~/.cache/ms-playwright/<browser>-<build>`) comes
the same way from any peer that has that exact folder, before Playwright's CDN; nothing else of a peer's home is ever
offered. With a fast internet line the gain is in bytes more than in time; on a slower line, or several machines at
once, it is in both.

**Docker images** (`ImageShare.cs`). While an agent is in a run it notes, from `docker events`, the images of containers that
Testcontainers or Aspire start there. An agent that joins asks its online peers for what they offer for the repository and
streams what it lacks from the peer's `docker save` into its own `docker load`, three images at a time, while it builds. What
is offered and what is not: decision 43.

**Bulk data stays out of the way** (`Pace.cs`). Orleans has one connection between two machines and sends in order, so a
membership probe waits behind everything queued before it. Three probes missed at 3 s each and a healthy machine is
declared dead. So each lane of a transfer asks for as much as a round trip of a quarter of a second carries (32 KiB to 1 MiB),
and an image has at most three pieces of 128 KiB under way. Over a link limited to 20 Mbit/s with packages and images copied at
once, a ping took 245 ms at the 95th percentile and nobody left the cluster (round 13).

## On an agent machine

### Builds on later runs

Every run used to rebuild NEXT's test projects from scratch: Cloud.Tests took 80 to 135 s on every run in the sandbox,
even when nothing had changed. The cause is flock's, in both modes:

- Every run snapshots a new commit: same tree, new timestamp.
- Since .NET 8 the SDK stamps the commit into every assembly (`InformationalVersion` `1.0.0+<sha>`) and into
  SourceLink data. A new commit therefore changes the generated AssemblyInfo of every project, and the whole graph
  recompiles.
- Verified in the agent:
  - a checkout of an identical tree at a new commit made the next build take 61 s instead of 11;
  - with `-p:IncludeSourceRevisionInInformationalVersion=false -p:EnableSourceControlManagerQueries=false` it takes
    2 s;
  - one changed line in Cloud.Tests takes 25 s (only that project recompiles).

flock now passes both properties to every test build (`RemoteHostExecutor.BuildProperties`), and a test builds a
project at two commits of the same tree and checks the assembly is not rewritten. The test projects' assemblies no
longer carry the commit hash, which tests have no use for. Worktrees and `obj/` directories were not lost: they
persist in the agent's flock home, including across container restarts in the sandbox.

### Required tools

A plan can declare the tools its shards need (`requires`, at the top level or per shard; [plan-schema.md](plan-schema.md)):

- a command on `PATH` (`"ffmpeg"`);
- or a path, optionally ending in a glob (`"~/.cache/ms-playwright/chromium-*"`).

When it joins a run, an agent checks the plan's requirements and tells the run grain which ones it lacks. The run grain
never hands such a machine a shard that needs one, and a retry no longer waits for a machine that could not run it
anyway. `machineStatus` events and `flock fleet status` list each machine's checked tools (`!ffmpeg` when missing).
When the machines in a run cannot take any of the queued shards, the client warns, naming the tool, and gives up after
`--agent-wait`, unless a machine that has it joins.

A required Playwright browser needs no root, so an agent gets it by itself: from a peer, else with the installer in the
repository's build output, which names the exact build. Anything else is the owner's to install; the run says what is missing
where, and `flock fleet doctor` prints the command.

### Transient machines: coordinators stay off them

A machine that comes and goes (the evening desktop) says so in its `fleet.json` (`"transient": true`, or
`add-machine --transient`). Its silo carries that as Orleans silo metadata. The run and fleet grains have a placement
filter, `[PreferStableSilos]` (`StablePlacement.cs`, on Orleans' placement-filter API, marked experimental in
10.4 as ORLEANSEXP004), which offers the resource-optimized director only non-transient silos when there are any,
and falls back to transient ones when nothing else is online. Shards still run on transient machines as on any
other; only the coordinator avoids them, so a desktop shutting down costs its shards a requeue but never moves the run.
`flock fleet status` marks transient machines `online*`.

Decision: a custom filter rather than Orleans' `PreferredMatchSiloMetadataPlacementFilter`, which prefers silos
matching the metadata of the silo making the decision: a call arriving at the desktop would prefer the desktop.

### The agent as a service

`flock fleet install-agent [--start]` writes `~/.config/systemd/user/flock-agent.service` for the running flock and this
machine's `fleet.json`, runs `systemctl --user daemon-reload`, and with `--start` enables and starts it. `--print` only
prints the unit; `samples/flock-agent.service` shows one. `--slots` and `--transient` go into `fleet.json`. No root is
needed. Logs go to `journalctl --user -u flock-agent`, and `loginctl enable-linger $USER` keeps the agent running without a
login.

Keep an agent's flock home outside any other repository. `dotnet test` looks for `global.json` in parent
directories, and a native agent whose flock home sat inside the Flock checkout picked up Flock's own `global.json`,
which selects Microsoft.Testing.Platform; it then refused NEXT's VSTest projects in under a second.

### Containers of Aspire's detached DCP

`flock env down --purge`, and the purge when an AppHost changes, remove the persistent containers flock recorded for
an environment. Aspire labels each container with the PID of the process that created it. Up to 13.4 that process ran in the
AppHost's session; since 13.6 DCP is detached: it runs in a session of its own under the user's systemd, and the creator is
`dcp run-controllers`, a child of `dcp start-apiserver --monitor <AppHost pid>`. So flock walks up a few parents from the
creator and looks for the AppHost's session or `--monitor <AppHost pid>`.

### Housekeeping

Nobody looks after `~/.flock` on an agent, so the agent does, at most hourly, before it writes a worktree
(`Housekeeping.cs`): per-run directories and warm-environment builds go after 14 days (never the build an AppHost runs from),
store blobs after a day without use (above), image lists after 30 days. On the machine that starts runs, `flock test` deletes
the TRX files of runs older than 30 days and keeps their events and summaries. Test processes run without core dumps.

## Setting machines up

### The fleet itself: `flock fleet init`

`add-machine --store` runs it for the first machine; by hand it is `flock fleet init --store-ssh me@server`. On the machine
that keeps the CA (the laptop) it:
1. creates the CA, or keeps an existing one;
2. over SSH on the always-on host, issues Redis a certificate, writes it to `~/.config/flock/redis/`, and runs
   `redis:8.0.2-alpine` in Docker with mutual TLS, AOF on `~/.config/flock/redis/data` and `--restart unless-stopped`,
   bound to the host's address;
3. gives this machine its certificate and `~/.config/flock/fleet.json`, keeping settings already tuned there;
4. checks that the store answers with this machine's certificate, and fails if not.

Docker missing or not usable by the user, and closed firewall ports, are printed as root steps. Running it again:
- keeps the CA, both certificates (unless the key no longer matches) and every setting in `fleet.json`, comments
  allowed; `--cluster-id` and `--name` default to what the file says, and a different `--cluster-id` is refused before
  anything changes;
- leaves a running Redis alone when image, port, bind address, CA and certificate are unchanged (a container label
  records them); otherwise it pulls the image first, so a failed pull never takes a working store down, and only
  then replaces the container. The data directory stays either way.

Plain `flock fleet init` without these options still only creates the CA.

### A machine: `flock fleet add-machine`

Run on the machine that holds the fleet CA. Before touching the machine it checks this one: the CA, its own certificate
(needed to check the join) and a flock build it can copy. Then, over SSH and without sudo, it:
1. looks at the machine (user, systemd user manager, linger, firewall, ICU, Docker group, installed flock, certificate and
   key, its current `fleet.json`);
2. issues its certificate (keeps a valid one from this CA with every requested name, when the key is there and
   matches) into `~/.config/flock/fleet/` (0700, key 0600);
3. checks .NET as `flock hosts setup` does and installs an SDK into `~/.dotnet` when none fits;
4. copies the running flock to `~/.local/share/flock/app.new` (skipped when the same build is there) while the old
   agent keeps running;
5. writes `~/.config/flock/fleet.json` from this machine's (cluster id, store) and what the machine's file already says,
   with the dotnet it found, and records the machine in this machine's `machines.json`;
6. stops the running agent and waits until it is gone, swaps the new flock in, and starts the agent as a systemd user
   unit; where there is no systemd user manager (containers), it starts the agent detached and says it will not
   survive a reboot;
7. prints, without running them, the commands that need root, also as one `ssh -t` line: ICU, the Docker group, linger, the
   firewall ports when they do not answer, a restart of the user's services when they predate the group. When it has to stop
   early it still prints all of them, so there is one line to run and not one per attempt;
8. waits until the machine is online with a status reported after the restart (so the agent it just stopped, still
   listed until membership drops it, does not count): 90 s, or 20 s when a root step is in the way.

Running it again changes nothing that is already right and restarts the agent. Without an option, what the machine's
`fleet.json` says stays. `flock fleet update` is the same for every machine in `machines.json`, in parallel.
`flock fleet remove-machine` undoes it.

### When no agent shows up

`flock test --fleet` and `flock fleet status` read the store's membership tables of every fleet protocol directly
(`flock/members/<clusterId>-p<N>` in Redis, over the same mutual TLS), so they can say why there is no agent:

| Situation | What flock says (sandbox, `scenarios.sh diagnostics`) |
| --- | --- |
| Only agents of another protocol online | `flock test`: "waiting for fleet sandbox-p3: no agent online speaks fleet protocol 3 (this flock's); agents of other protocols are online (protocol 4: agent-p2): update flock there, e.g. flock fleet add-machine again, or use a matching flock here", every 20 s, then gives up with the same reason. `flock fleet status`: "agent-p2  incompatible  protocol 4  127.0.0.1:11115@…" |
| The store is not reachable | "the store is unreachable (is Redis running, is the address in fleet.json right, and does no firewall block its port?): 127.0.0.1:6399"; retried for 60 s, since a restarting store comes back |
| This machine's certificate is not from the fleet's CA | "the store rejected this machine's certificate (it is not from this fleet's CA, or it expired): 127.0.0.1:6390", at once |
| No agent ever / none now | "no agent has ever joined this fleet on this protocol …" or "no agent online; the last one seen was desktop at 18:40" |

A member counts as live when Orleans says active and it wrote its I-am-alive within two minutes: a machine that died
alone is never declared dead by anyone. The Orleans client otherwise searches for a gateway for minutes before
failing; flock bounds each attempt to 20 s and diagnoses before and between attempts.

## Decisions

Each decision with its reason, in the order they were made; a decision that a later one replaced says so and keeps only its
gist. "Verified" means checked when it was made, against the Orleans 10.4.2 binaries
(decompiled), the docs XML in the packages, or a run.

1. **Orleans 10.4.2, inside the one `flock` tool.** It was the latest stable release on NuGet (2026-12-19). One
   package and one binary per machine: the agent needs the same host-side code as SSH mode (worktree locks, jobs,
   warm environment), and a separate agent package would only add a version to keep in step.
2. **Pull, not push.** Agents ask for work when a slot is free. That gives work stealing, lets late joiners take part
   without rebalancing, and keeps the resource decision local, where the numbers are fresh.
3. **No shard grain; leases in a persisted run grain.** The work has to run where the worktree and build are;
   placement cannot choose that. The run grain writes its state to Redis before every reply that changed it, so
   failover is "activate somewhere else and read".
4. **ETag conflicts and failed writes: reload, then re-apply or let the caller retry.** A paused silo can process the calls
   queued for it after it wakes up and before it learns that it is dead, so for a moment two activations exist. Storage ETags
   serialise them: whichever write loses reloads and re-applies its operation. Found by the pause scenario; covered by a test
   that writes behind the grain's back.
5. **Events in the run state; the client long-polls.** A run has a few hundred small events. Keeping them in the
   persisted state means a coordinator that moved resumes the client's stream exactly, with no epochs or
   snapshots. `GetEvents` is `[AlwaysInterleave]`, so a waiting poll never blocks `Take` or `Complete`. It returns
   only events already in storage, because unpersisted ones can vanish on a reload and their sequence numbers get
   reused. Orleans streams would need a queue provider and pub-sub storage; observers do not survive a coordinator
   move.
6. **Redis for membership and grain state** (`Microsoft.Orleans.Clustering.Redis`, `…Persistence.Redis`).
   - Both providers work for the sandbox and the home fleet. Redis is one small container with no schema. ADO.NET
     needs Orleans' SQL scripts for the main, clustering and persistence tables applied first, and a Postgres to
     keep for it.
   - The same Redis holds run state, so a fleet has exactly one dependency.
   - It runs with AOF (`appendfsync everysec`), so a restart keeps the membership table and the runs. The
     redis-restart scenario reloaded the AOF in 0.011 s mid-run without disturbing the run.
   - It must live on an always-on machine; while it is down, running silos keep their cached view, but nobody joins,
     nobody is declared dead and new runs cannot start.
   - Grain state entries expire 7 days after their last write; the membership table never expires.
7. **Faster, simpler failure detection.**
   - Probe timeout 3 s with 3 missed probes; a killed machine was declared dead in 3 to 6 s, a paused one in 6 to
     11 s across runs.
   - Orleans 10's connection-liveness check is off (verified in the decompiled `ClusterHealthMonitor`). It suppresses
     death votes while the connection to the suspect saw a message within probe cycle × missed probes, which is
     36 s here. That protects busy servers from GC-pause false positives, but a paused machine then stayed "alive"
     for the whole 40 s pause with the run stuck on it. At home a silent machine is far more likely asleep, and a
     false positive costs one re-run shard.
   - Response timeouts are 15 s on silos and 10 s on clients instead of 30 s, since every fleet call is short (the
     longest is the 5 s event poll). With 30 s, the client's view lagged 27 s behind a failover the agents had long
     completed.
8. **The agent supervises its silo.** Orleans' `FatalErrorHandler` calls `Environment.FailFast` when a silo learns
   it was declared dead (verified). The agent registers its own `IFatalErrorHandler`, which stops the host; the
   agent then starts a new silo (a new generation) in the same process. A machine that slept rejoins by itself.
   On real machines a systemd unit with `Restart=always` is the second line of defence.
9. **The fleet protocol version is part of the Orleans cluster id** (`<clusterId>-p<N>`). Builds that cannot talk to
   each other form separate clusters and never host each other's grains. Within one protocol, `Join` also refuses a
   protocol mismatch with a `hostSkipped` event, and `hostJoined` records each agent's build.
10. **Resource-aware placement is the agent's decision, fed by the fleet's live state.**
    - A slot only asks for a shard when the CPU left for one more shard is at least half of one slot's share, and at
      least 768 MB of memory is free. Share = CPUs ÷ slots. CPU left = quota − max(load × quota, running shards ×
      share): the machine's own shards count at their share, so only CPU used by something else makes it step aside.
      The load is smoothed, and attempts that ended in the last 4 s still count as running, because their CPU
      lingers in the average. An earlier version left an idle single-slot agent deferring right after its own shard
      ended; using the raw sample instead let a busy agent slip through whenever the overloaded host denied it its
      quota.
    - When it is busy, it leaves the shard to another online machine in the run with clearly more free CPU,
      according to that machine's `MachineGrain` status. In the first 10 s of a run it waits to see who joins.
    - The deferral is capped at 30 s, so a loaded machine still helps on long runs, and a machine alone in a run
      never defers.
    - CPU and memory come from the cgroup (`cpu.stat` over `cpu.max`, `memory.current` less inactive file cache over
      `memory.max`) when the agent runs in a container, else from `/proc/stat` and `/proc/meminfo`. They cover the
      whole machine or container, not just the agent.
11. **`[ResourceOptimizedPlacement]` only for the run and fleet grains, with machine-level numbers.**
    - Verified by decompiling: Orleans' own statistics provider reads the `System.Runtime` `cpu-usage` counter and
      GC memory, which describe the silo process only. Builds, test processes and containers would be invisible to
      it.
    - The agent replaces `IEnvironmentStatisticsProvider` with one fed by the sampler above. `EnvironmentStatistics`
      has only an internal constructor in 10.4.2, so it is built through `[UnsafeAccessor]`, a contained hack to
      revisit on upgrades.
    - This genuinely fits the coordinator: the run grain lands on a machine that is not busy. It does not fit
      shards (decision 3).
12. *Replaced by 34.* Code went to the agents with git, over HTTPS from a port on the client.
13. *Replaced by 34.* TRX files went back to the same port.
14. **Mutual TLS everywhere, with a private CA.**
    - `flock fleet init` creates an ECDSA P-256 CA (10 years). `flock fleet cert <name> --san …` issues node
      certificates (2 years, server and client auth, `O=flock-fleet`, backdated a day for clock skew).
    - Orleans silos and gateways use `UseTls` with `RequireCertificate` both ways, and the validation callback
      accepts only chains to the fleet CA. The system trust store plays no part, and `AllowAnyRemoteCertificate` is
      never used.
    - Redis runs with `tls-auth-clients yes`.
    - Host names are not checked between silos, since home IPs change.
    - Details: [fleet.md, Security](fleet.md#security).
15. **The sandbox runs agents as executables wrapping `docker run`, on the host network.** See
    [sandbox/fleet/README.md](../sandbox/fleet/README.md). In short: host networking makes the ports that
    Testcontainers and Aspire publish reachable at `localhost` from inside an agent (`TESTCONTAINERS_HOST_OVERRIDE=localhost`).
    Aspire 13.6.5 did not start a `--network host` container (a spike: nothing started, no error, while the same
    container without the flag came up at once). Agent state sits at identical paths inside and out, agents share
    the host PID namespace, and each has its own NuGet cache.
16. **`FLOCK_AGENT` is the one new contract for repositories.** Agents export it to the warm AppHost and to shards.
    An AppHost with fixed container names adds it when agents share a Docker daemon (docs/warm-env.md). Nothing
    project-specific went into flock.

17. **Onboarding runs from the CA machine over SSH, never as root** (`fleet init`, `fleet add-machine`). Root steps
    (linger, firewall, docker) differ per distribution and are the owner's call, so they are printed, not run.
    flock copies itself (a tar of the running build) instead of depending on a package feed. Without a systemd user
    manager the agent starts detached and says it will not survive a reboot.
18. **Coordinators avoid transient machines** through an Orleans placement filter on silo metadata
    (`StablePlacement.cs`), not by excluding them: with nothing else online, the run still gets a coordinator.
19. **Diagnostics read Redis membership directly**, because a client of one protocol cannot join another protocol's
    cluster to ask it.
20. *Replaced by 34.* The client's inbound port could be chosen per run.
21. **A re-run keeps what is there; options override it.** `init` keeps the cluster id, name, TLS directory and every
    other key of `fleet.json`, and refuses a `--cluster-id` that differs from the file's. `add-machine` keeps the
    machine's slots, ports, advertise address, store and transient flag unless an option is given
    (`--transient false` undoes the flag). The alternative, options as the whole truth, silently reset hand-tuned
    machines whenever the owner re-ran the command to update flock, which is the documented way to update.
22. **A change to the grains or the queue rules raises the fleet protocol** (now 5). Old and new agents then form separate
    clusters (decision 9), and the diagnostics name the old ones. Additive fields do not raise it.
23. **flock plans by itself; a repository keeps its defaults in a checked-in `.flock.json`** (round 7). Fable's ranking
    suggested a `planCommand` hook that runs the repository's own planner. Rejected: every repository would then need a
    planner, and NEXT's needs a restored, Release-built solution to list its tests. flock's planner needs neither. It
    finds test projects by evaluating `IsTestProject` (cached per project-file change), splits by test class from the
    TRX timings flock already collects, and covers new classes with a remainder shard. Nothing NEXT-specific is in
    flock; NEXT's base filter, runsettings, AppHost and required tools are four lines of its `.flock.json`.
24. **Shards split by class with `FullyQualifiedName~Ns.Class.`, plus one `!~` remainder shard** (round 7), not
    method lists. Method lists need test discovery on the client (a build). They also miss tests added after the
    timings were taken. Each class filter carries the trailing dot, and classes whose names contain one another are
    kept in one shard (compared without case, as VSTest's `~` does). So the listed shards and the remainder partition
    a project exactly. Proven on the sample (a class added later ran in the remainder shard) and on NEXT.
25. **Shard size from a fitted wall-time model, not class sums** (round 7). xUnit runs a project's classes in parallel,
    so NEXT's Cloud.Tests sums 6,196 s of class time but runs in about 430 s. Each run records, per shard, its wall
    time against the class time it held. The plan fits start-up plus rate to those samples (least squares, falling back
    to a plain ratio). It splits a project into `ceil(rate x class time / max(shardSeconds - start-up, start-up))` shards
    (default 240 s). Start-up counts inside the target, and a shard always gets at least as much work as start-up.
    The count uses the work alone, so it does not creep upward run after run. For NEXT's Cloud.Tests (49 s start-up,
    about 1,130 s of work, fitted from one run) that is 6 shards, what round 5 chose by hand. The first default,
    120 s, gave 10. Only runs of flock's own
    plans replace the samples; a `--plan` run or a rerun only merges classes in.
26. **`flock test` picks the mode from what answers, not from a flag** (round 7). `flock test` reads the store's membership
    (one Redis round trip, up to 20 s when the store is down). It takes the fleet when an agent of its protocol is live, else
    hosts.json, else this machine. The first line names the choice and why the fleet was passed over. A silo killed without
    leaving still counts as live for up to 2 minutes (its last heartbeat). In that window `flock test` picks the fleet and
    then waits `--agent-wait` for it, as before. `--fleet`, `--ssh` and `--local` force a mode.
27. **The client updates agents to its build. Agents never pull an update themselves** (round 7).
    The machine holding the CA already has the SSH access and the code to set a machine up (`add-machine`). It now
    records each machine in `machines.json` and repeats `add-machine` for agents that report another build (a hash of
    `Flock.dll`, new in `MachineStatus`) or another protocol, in parallel, before the run. Agent-side pulling would
    need a distribution channel and a trust decision about code that arrives that way; this needs neither. An agent
    busy with a run (another client's, on another build) is left alone, so two clients on different builds never
    restart each other's agents.
28. **The root steps are still printed, not run** (round 7), but also as one `ssh -t <machine> '<step> && <step>'`
    line per machine, so sudo asks once. Running sudo from flock would need a password in flock's hands or a TTY in the
    middle of a parallel setup.
29. *Replaced by 34.* Four client ports, 7480 to 7483, tried in order.
30. *Replaced by 34.* Code pushed with git over SSH instead of a relay agent.
31. *Replaced by 34.* New fleets pushed, existing ones pulled.
32. **Agents install only what needs no root and has one right version** (round 8). Playwright's browsers qualify: the
    CLI in the repository's build output names the exact build. SDKs do not: an agent installing a newer SDK would not
    use it unless its fleet.json names that dotnet, which `add-machine --repo` already arranges. System packages
    (ffmpeg, Chromium's shared libraries) need root and stay with `flock fleet doctor`, which prints the command.
33. **`flock fleet doctor` reads, never writes** (round 8). Every fix is printed. `flock fleet update` remains the
    command that changes machines. It is safe to run any time, also during a run.
34. **Code and results over the cluster, not git or SSH** (round 10; replaces 30 and 31). Every machine and the client
    are already joined by Orleans over mutual TLS, so the snapshot and the TRX files travel there too, through a
    `ContentGrain` per machine. That drops the client's port (pull) and the run-time SSH (push) together, a fleet set
    up by hand can take part again, and machines copy from each other, so the laptop's often slower link carries each
    blob once per run. Fleet protocol 5; `--push`, `--client-port`, `--advertise` and `"transfer"` are ignored with a
    note. SSH mode keeps git.
35. **Git blob ids as content ids, whole files as the unit** (round 10). The client gets the ids for free from the
    snapshot's tree, and an agent checks them with SHA-1 without git. Whole files, not deltas inside files: NEXT's
    large files are binaries that rarely change (ffmpeg's libraries at 98 and 96 MB, a 30 MB model), and its sources are
    small, so a changed file is cheap to send whole. git on the client still picks the files (`.gitignore`) and names
    the snapshot; nothing git leaves the laptop.
36. **The client calls; machines copy from each other** (round 10). Every call is client-to-grain or grain-to-grain
    request/response (`Put`, `Read`, `CopyFrom` with a 20 s budget and a 2-minute response timeout), so nothing
    depends on observers that return values, and the client stays outbound-only. A machine's grain is pinned to its
    silo by a placement filter on the silo name; with the machine gone the call fails instead of creating a store
    elsewhere.
37. **A worktree is written from a manifest, only where it changed** (round 10). `git checkout` kept unchanged files'
    timestamps, which incremental builds depend on; so does this: a file flock wrote and nobody changed since (same
    id, size and timestamp in `wt-N.state`) is not touched, and a file with no record is compared by content. That is
    also how a worktree git made migrates without a rebuild (NEXT: 4,972 files, 0 written). Files tests leave
    behind: decision 48.
38. **Measure on the cluster's own counters** (round 11). Orleans meters every message (header plus body) per process;
    an agent's content grain reports its process's totals, so the client prints each machine's cluster traffic for
    the run, and `flock fleet traffic` shows it over any interval. Each machine also reports how long it waited for
    the code, wrote its worktree, and what NuGet restore downloaded. Redis' own `INFO stats` covers the store.
39. **Peers share NuGet packages and Playwright browsers** (round 11; Docker images: 43). The baseline put a cold
    machine's network cost there, not in code. Packages are immutable folders with a completeness marker, the repository's
    build says which it used, and a hard link offers them at no disk cost.
40. **Rejected, with the numbers** (round 11):
    - *SSH connection reuse and parallel git pushes*: there is no SSH or git at run time since round 10.
    - *Trimming Orleans calls* (status every 2 s, renewals every 5 s): a warm NEXT run moves about 4.5 MiB per agent
      in 11 minutes (about 7 KB/s, 5,000 messages); Redis about 7 MB per run. Nothing a LAN or Wi-Fi notices.
    - *One machine builds, the others fetch its bin/ output*: obj/ holds absolute paths of each machine's worktree,
      so copied outputs are rebuilt or wrong; daily builds are already incremental (1 to 35 s), and a cold build is
      compiler time once packages are there (115 s on the 2-CPU agent).
    - *A delta manifest*: the manifest (587 KiB for NEXT) now leaves the laptop once per run and peers copy it.
41. **Wake-on-LAN is off by default** (round 11). `flock fleet wake` and `"wakeOnRun": true` need the NIC's wake setting
    (root, once, outside flock) and a machine on the same network; a wake that fails costs nothing, but sending
    packets on every run is the owner's choice.
42. **A blob's last use is kept in memory, not as its file's timestamp** (round 11, from the review). Shared package
    files are hard links into the store; touching them would make MSBuild see a changed reference. A restarted agent
    goes by the files' write times, and what worktrees and offered manifests name is always kept.
43. **Docker images are streamed from a peer, `docker save` into `docker load`** (rounds 12 and 13).
    - *Not through the content store*: that would keep every image twice on both machines. The stream goes through grain
      calls, so it needs no port, registry or root; a registry mirror would need the Docker daemon's configuration changed
      on every machine.
    - *Which images*: those of containers with Testcontainers' or Aspire's labels, created while the agent is in a run; for
      Aspire it also checks that the process that created the container carries `FLOCK_AGENT`, so somebody's own Aspire session
      does not count. Containers started any other way (`docker run` in a script, compose) are not noted: the tests pull those
      images as before. The list is per repository (`~/.flock/store/images/<repo>.json`). An image is offered while it was used
      within 30 days, and within 7 days of the repository's most recently used one, so a replaced version drops out.
    - *Only images from a registry are offered*, never one built on that machine: elsewhere it would be somebody's old build
      under a current name. Newer versions of Docker 29 say which is which (`Identity`) and the classic image store shows it by
      the registry digest. Ubuntu's Docker 29.1 with the containerd store says nothing, so the agent notes the pulls Docker
      reports as events, with the image's id at that moment.
    - *Not offered*: `latest`, tags the peers have different versions of (compared by registry digest: the local id depends on the
      image store), images named by digest (Testcontainers' 2 MB ryuk; Docker cannot load one under a name), and images from
      a registry on `localhost`. The tests pull those.
    - *An image that exists under the name is never replaced*, whatever its version; that is checked right before the
      load and again before its last piece. Platforms must match, and both machines need room for the image twice plus 5 GB.
    - *Who waits*: the code, NuGet and the build do not; the warm environment and the first shard do, for at most five
      minutes. When the run ends first, the agent lets go of the worktree and the copy goes on for up to half an hour: on a slow
      link a new machine would otherwise start over with every run and never have the images. Any failure leaves the image to the
      tests' own pull; Docker keeps nothing of a load that broke off.
44. **Bulk transfers pace themselves by the round trip** (round 13), instead of a fixed window. A review found that the 24 MiB an
    image copy could have queued would get a healthy machine declared dead below about 130 Mbit/s. Fixed small pieces would
    waste a gigabit LAN. Orleans has no priorities between messages and one connection per pair of silos; a second connection
    for bulk data would be a second port and a second protocol.
45. **An agent cleans up after itself** (round 13): test leftovers before the next run, runs and environment builds after 14
    days. One sandbox agent had collected 24 GB of test videos in a week. A worktree's build output is never touched, so builds stay
    incremental.
46. **A drain survives a restart** (round 13). It is a file in the flock home (`drained`): a machine drained for the evening must
    not take shards again because its agent was updated or the machine rebooted. The agent says so in every report, and the
    machine's grain takes it over when it has no word of its own: Orleans also ends that grain when another machine's silo stops.
47. **All root steps at once** (round 13). `add-machine` stopped at the first thing that needed root and named only that, so a bare
    machine took three attempts. It now names everything the machine will need whenever it stops.
48. **Files that tests leave in a worktree are deleted before the next run** (round 13), as `git clean -fd` did before round 10, but
    not build output: a list of what was there after the build, before the first test, tells them apart. `obj`,
    `node_modules` and directories with a leading dot (`.next`, `.vite`) are never cleaned: a warm environment's frontend may still
    use them, and .NET's default globs skip dotted ones.
49. **The setup is tested on machines, not only on processes** (round 13): `sandbox/machines/` runs containers with their own
    systemd, address, sshd, Docker daemon and firewall. The fleet sandbox shares one network, one Docker daemon and one PID
    namespace, and so hid that a user manager keeps its old groups, that image sharing offered nothing on Ubuntu's own Docker,
    and that two parallel updates raced on a cache file. They are not `--privileged`: a systemd with the host's devices and
    `/proc/sys` could change the host.
50. **A browser that cannot start counts as missing** (round 13). Agents install Playwright's Chromium themselves, but not its
    shared libraries, which need root. On a plain Ubuntu server NEXT lost one test of 5,862 that way, with nothing in `doctor`.
    `add-machine` and `doctor` now look for the libraries, with `ldd` or, before the browser is there, in the loader's cache, and
    name the packages. The machine gets no shard that requires the browser until they are installed.

## Risks

- **Version skew.**
  - Agents and clients of different fleet protocols simply don't see each other: a separate cluster per protocol.
    The client names the agents of other protocols.
  - Within one protocol, mixed flock builds share grains. A run grain then runs the code of whichever agent hosts
    it, so a behaviour change without a protocol bump can surprise. Bump `FleetProtocol.Version` on any change to
    the grains or the queue rules.
  - Orleans itself must match: 10.4.x on all machines, which one flock build guarantees.
  - .NET SDKs per machine are as in SSH mode (`flock hosts setup`).
- **Redis is a single point of failure.** Without it no run can start, and death detection stops. It needs a machine
  that is always on; the laptop is not one.
- **Sleeping machines.** A suspended laptop is a paused silo:
  - its attempts move after 6 to 11 s, and on wake-up it rejoins as a new silo;
  - its in-flight test processes are killed on wake-up, but processes started outside flock's job control would
    not be.
  - If the client laptop sleeps, the run grain cancels the run after 120 s.
- **The `[UnsafeAccessor]` into Orleans' internal `EnvironmentStatistics` constructor** can break on an Orleans
  upgrade. The failure is loud: a `MissingMethodException` at the first placement.
- **The coordinator on a machine that disappears.** Machines marked transient do not get it. An unmarked machine
  that disappears still costs one coordinator failover (seen: 5 to 9 s).
- **Orleans 10 reactivated the run grain on a surviving silo when another silo died**, even when the grain's own
  silo was fine (kill and churn scenarios). Nothing was lost and the client re-polled. I assume this comes from
  grain-directory partitions moving, but did not confirm the cause in Orleans' source.
- **Clock skew.** The diagnostics call a member live when its I-am-alive time is within two minutes of the reader's
  clock, so machines more than two minutes apart would show live agents as gone. NTP keeps home machines far closer.
- **Measured with sleep-based sample tests.** CPU load does not slow them down, so the placement scenario shows the
  routing decision, not a speed-up; with real CPU-bound tests the trade-off should favour it, but that is untested.
- **Leaving and rejoining a run after a coordinator outage of more than 3 minutes** is unit-tested only; no sandbox can partition
  one machine from another for that long without also cutting Redis.
- **Three of NEXT's video and media tests** failed once on the laptop and passed on retry elsewhere (round 6); not investigated.

## Kubernetes later

Nothing here blocks it:

- **Clustering.** Redis works the same from pods. `Microsoft.Orleans.Hosting.Kubernetes` (10.4.2 is on NuGet)
  adds pod-aware silo configuration and removes dead pods from membership faster. Use it alongside, not instead
  of, the Redis provider; the clustering setup is all in `FleetConfig.ConfigureSilo`.
- **Packaging.** The agent is `flock agent` in an image like `sandbox/fleet/node/Dockerfile`. A StatefulSet would
  give agents stable names (`FLOCK_AGENT`/`--name`) and a volume for the flock home (content store, worktrees,
  NuGet cache). Advertise the pod IP (`--advertise $(POD_IP)`) and expose silo and gateway ports in-cluster.
- **Docker.** Agents need a Docker daemon for Testcontainers and the warm environment. Agents sharing one daemon
  need one PID namespace (`hostPID`), or Aspire's DCP deletes the other agents' session networks (round 6). Options: a
  Docker-in-Docker sidecar (privileged), the node's socket (as the sandbox does), or Testcontainers' Kubernetes
  alternatives. This is the real work.
- **Code transfer.** Nothing extra: code and results go over the gateway connection the client opens anyway.
- **Certificates.** Mount the node certificate as a Secret; cert-manager with the fleet CA as an issuer could
  replace `flock fleet cert`.
- A kind cluster could replace the sandbox's Docker setup for testing.
