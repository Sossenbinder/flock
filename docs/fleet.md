# flock fleet mode: Orleans

Status: a working prototype on branch `fleet-orleans`, proven on a simulated cluster (`sandbox/fleet/`), not yet tried on
the real laptop and desktop. SSH mode (`hosts.json`) is unchanged; `flock test` picks the fleet only when an agent is
online.

The upfront plan, Fable's review of it, and which review points were adopted or rejected (and why) are in
[fleet-plan.md](fleet-plan.md).

## Summary

Round 12 (latest): **Docker images from peers.** A new machine streams the images a repository's tests use straight from
a peer's Docker into its own while it builds, instead of pulling them. NEXT's set (neo4j enterprise, postgres 18.3 and
16-alpine, minio; 944 MiB on the wire, about 2.9 GB unpacked) took 20.3 s from the other agent against 39.4 s from the
registry, both three at a time. Measured with a Docker daemon per agent, which the sandbox can now do
(`FLEET_DOCKER`, `scenarios.sh images`). Decision 43; NEXT itself has not run this way (see the open points).

Round 11 (overnight): **networking measured, and a new machine's downloads from its peers.** Each run now
reports, per machine, how long it waited for the code, what NuGet downloaded and what came from a peer, and its
cluster traffic; `flock fleet traffic` shows any interval. The baseline showed that warm and daily runs barely touch
the network (NEXT: about 7 KB/s per agent), and that a new machine's cost is the internet: 3.9 GB of NuGet packages
per machine for NEXT, about 3 GB of Docker images and a 120 MiB browser, against 321 MiB of code that already came from
a peer. Now a machine copies the packages and browsers it lacks from a peer that has them: a new NEXT agent got 3.9 GB
of packages from the other agent in 17 s and **794.7 KiB instead of 3,901 MiB from nuget.org**, its code from the other
agent too (nothing from the laptop), and was ready 2:39 after joining instead of 3:37. The run's manifest leaves the
laptop once per run (NEXT daily: 587.6 KiB from the laptop instead of 1.15 MiB). Wake-on-LAN (`flock fleet wake`, `"wakeOnRun": true`) is there, off by
default. Rejected with numbers: SSH reuse and parallel pushes (no SSH since round 10), trimming Orleans calls, sharing
build output, Docker images from peers (not measurable here). Fable reviewed rounds 10 and 11: 12 findings, all fixed.
See "Networking" and "Review of round 11".

Round 10: **code and results over the cluster.** The fleet no longer uses git or SSH to move code. Each
machine keeps a content store behind a grain on its own silo; the laptop sends each file no machine has once, machines
copy the rest from each other, and agents write only the changed files into their worktrees, so builds stay
incremental. TRX files come back the same way. Gone with it: the laptop's port 7480, `git push`/`scp` at run time,
machines.json as the run's admission list, `mirror.git` on agents (fleet protocol 5; old flags only print a note).
On NEXT in the sandbox: a fresh agent copied 321 MiB **from the other agent** in 3.8 s and got only the 587 KiB
manifest from the laptop; an agent whose worktree git had made migrated with 0 of 4,972 files rewritten and built
Cloud.Tests in 5 s; **5,862 passed, 0 failed in 516 s** with plain `flock test`. A second run with one changed line sent 1.1 MiB in all, mostly the two manifests. See "Code and results".

Round 9: the owner's steps are now one copy-paste block for the real machines ("What's left"), and the
ports and security text now matches push fleets. A Bootstrap test had written a test certificate into this user's
`~/.config/flock/fleet` on every run since round 5; `fleet init` now puts certificates next to the fleet.json it
writes, and the stray files are gone. A push run logs what it sent per machine. Not run: NEXT on a push fleet. A
bare push fleet was ready (.NET 11, ffmpeg, Chromium's libraries), but the laptop's 1-minute load stayed between 57
and 111 from 13:30 to 14:45 (other sessions), never under 25.

Round 8 (2 hours 45 minutes): **no inbound port, a doctor, tools agents install themselves, and one step
fewer.**
- **No inbound port on the laptop.** A push fleet sends the snapshot to each agent with `git push` over SSH and
  copies results back with `scp`; the laptop opens no port. New fleets push by default. Proven with an unroutable
  advertise address and no listening socket in the client process. Both samples passed; the git push took 0.4 s per
  machine, and a run took about as long as a pulling one (26 s against 24 to 32 s for the sample).
- **`flock fleet doctor`.** It checks every machine from here, read-only, in 4 s for two machines: the store, SSH,
  the agent's protocol and build, .NET and the tools the repository requires, Docker, linger, the agent's ports, disk
  and clock. It prints the exact fix for each problem, and a machine's root fixes as one `ssh -t` line. In the
  sandbox it reported "all good". With an agent stopped and a tool missing it found 5 problems, and after the printed
  fix it was "all good" again.
- **Agents install what they can.** A required Playwright browser is installed without root after the build, with the
  Playwright CLI from the repository's own build output, so it is exactly the build that repository wants. Both bare
  sandbox machines installed `chromium_headless_shell-1194` (about 18 s after joining) and ran the shards; before
  this they were turned away. A tool that needs root (ffmpeg) stays missing with the reason, in the run output and the
  UI.
- **Timings per project path.** Two `Tests.csproj` in different folders keep their own timings: `a/` split in two from
  its own, `b/` stayed whole.
- **Fewer owner steps.** `add-machine server --store` sets the fleet up, so there is no separate `fleet init`. A push
  fleet needs no firewall step on the laptop. The first run is now 6 commands and one file (the root lines included),
  against 8 in round 7 (171 s in the sandbox from bare machines).
- Fable's review of the round's code found 10 problems; all are fixed, with tests where there is logic (see "Review
  of round 8").

Round 7 (4 hours): **`flock test`, with nothing else, in a .NET repository.**
- It plans by itself (no plan file, no `--shard-project`). It finds the test projects and splits long ones by test
  class from earlier runs' timings, with a remainder shard so new classes still run. A repository keeps its defaults in
  a checked-in `.flock.json`.
  On NEXT in the sandbox, `flock test` and a `.flock.json` of nine lines gave **5,862 passed, 0 failed**, the same
  count as NEXT's own planner. The next run split Cloud.Tests into 6 shards from the first run's timings (5,862 passed again; shards 191 to 245 s, one 440 s).
- It picks the mode by itself: the fleet when an agent is online, else hosts.json's SSH hosts, else this machine. The
  first line says which and why.
- Agents follow the client's build. After `./install.sh`, the next `flock test` updates every agent on another build
  or protocol: in parallel, 6 to 8 s, then the run. `flock fleet update` does the same on demand and skips machines
  already current.
- `./install.sh` replaces the versioned pack and install commands and the PATH fix. `fleet init` finds the laptop's
  address itself. `add-machine --repo` installs what a repository's tests need and names the required tools a machine
  lacks. Each machine's root steps also come as one `ssh -t` line.
- A failed run writes `rerun.json` with only the failed tests and prints the command for it. After 60 s of silence
  the terminal says where the run stands. A second concurrent run from the same laptop takes the next client port.
- The first run, from bare machines to the last result, is now 8 commands and one file, down from about 19 commands, a
  plan file and the laptop's IP address (counted for two machines, below). A daily run is one command
  (`flock test`), down from two, and a flock update is two (`./install.sh`, `flock test`), down from three plus one
  per machine. Timed in the sandbox from deleting the machines to the last result (`scenarios.sh firstrun`):
  124 s on the final head, with every run passing (earlier runs 148 to 183 s). The time per step did not change; the gain is in commands and in what the owner has to
  know.
- Fable ranked the friction; the table below says what happened to each item. Fable's review of the round's code
  found 12 problems, a second pass 10 more; 21 are fixed (with tests where there is logic), 1 is left as a nit (see
  "Review of round 7"). The sandbox runs found 3 mistakes of mine, all fixed.

| # | Friction (Fable's ranking, by cost to the owner) | Done |
| --- | --- | --- |
| 1 | The plan file is mandatory and comes from NEXT's own script | **Removed.** flock plans by itself; `.flock.json` holds the repository's defaults; `flock plan` shows the plan |
| 2 | Timings never flow back to the planner | **Removed.** `.flock/timings.json` is updated after every run and drives the next plan |
| 3 | `--fleet` must be typed | **Removed.** flock picks the mode from what answers; `--fleet/--ssh/--local` force one |
| 4 | Updating agents means retyping add-machine per machine | **Removed.** `machines.json` registry; `flock test` updates stale agents; `flock fleet update` |
| 5 | A different build within one protocol goes unnoticed | **Removed.** Agents report a build hash; stale ones are updated; the Fleet page marks them |
| 6 | Install needs a version stamp and a PATH fix | **Removed.** `./install.sh` |
| 7 | Root steps are printed, never run | **Shrunk.** One `ssh -t` line per machine; still the owner's to run (decision 28) |
| 8 | Missing tools show up only at run time | **Shrunk.** `add-machine --repo` names the required tools a machine lacks |
| 9 | Client port 7480 is fixed (a second concurrent run fails) | **Removed.** A run whose port is taken uses the next of 7480 to 7483; the firewall step opens all four |
| 10 | No client off the LAN (relay) | Not done (L); see "The client's inbound port" |
| 11 | No progress in the terminal; the summary does not say what next | **Removed.** After 60 s without a line: "progress: 3 of 10 shards done, 2 running (Cloud.Tests-4 on server, …)"; a failed run prints the rerun command |
| 12 | `flock doctor` covers SSH hosts only | Not done as a separate command: `flock fleet update --force` re-checks every machine and prints its fixes |
| 13 | add-machine flags (`--plan` inside the checkout, `--san` repeating the host) | **Shrunk.** `--repo <checkout>`; `--san` is not needed when the SSH host is the address |
| - | `fleet init --advertise` needs the laptop's IP | **Removed.** Found from the route to the store |

Round 6 (1 hour):
- The Aspire.Hosting.Testing retries have a proven cause, the sandbox's: Aspire's DCP deletes session networks whose
  creator PID it cannot see, and the simulated machines had separate PID namespaces on one Docker daemon. Reproduced
  without flock, read in DCP's logs, fixed with `--pid host` (see "Aspire.Hosting.Testing on the fleet").
- The coordinator's silo was killed mid-run five times; every run finished (32 or 7 tests, 29 to 124 s). Agents never
  had to leave and rejoin, because the run grain came back within about 10 s; the leave-and-rejoin path stays
  unit-tested. The agent's outage clock now counts from the first failed call, not its 10 s timeout.
- NEXT on a fleet with the laptop as a native agent (plus sandbox agent-1): **5,862 passed, 0 failed in 350 s**.
- A busy client port (7480) now gives a one-line error naming `--client-port` instead of a stack trace.

Round 5 (2 hours):
- The owner's steps, followed literally from bare Ubuntu machines (no .NET, no ICU) in the sandbox: init 4 s,
  add-machine 6 s (97 s with the SDK download), then the sandbox sample, `samples/aspire-env` and **NEXT on that
  fleet: 5,862 passed, 0 failed in 305 s** (warm; 413 s cold). Six gaps found and fixed (see "Rehearsal from bare
  machines"); the biggest: flock agent's default ports were Orleans' own 11111/30000, which NEXT's Orleans tests bind,
  so they failed on every fleet machine. The defaults are now 11311/30311.
- `flock fleet add-machine --plan <plan>` installs the SDK and runtimes the plan's repository needs (NEXT: .NET 11).
- A Fleet page in `flock ui`: machines, state, slots, CPU, memory, tools, environments, the shards each machine runs
  and which run's coordinator it holds.
- `samples/aspire-testing`: Aspire.Hosting.Testing tests sharded on the fleet, with guidance on per-shard resources
  versus a warm environment and on Docker contention.
- A final Fable review found five problems; all fixed with tests (see "Review of round 5").

Round 4 (25 minutes): the owner's install step was rehearsed literally and fixed (`dotnet tool update` kept the
old build because the version never changes; each build now gets its own version), and step 5 no longer points at a
NEXT plan as if it ran anywhere. Not done, left for the next round: a from-nothing rehearsal on SDK-less machines, the
fleet view in `flock ui`, an Aspire.Hosting.Testing sample sharded on the fleet, and a final review.

Round 3:
- A fleet takes two commands from the laptop:
  - `flock fleet init --advertise <laptop ip> --store-ssh <user@server>`: the CA, the laptop's certificate and
    `fleet.json`, and Redis on the always-on server.
  - `flock fleet add-machine <name> --ssh <user@host>` per machine: certificate, `fleet.json`, flock, .NET and a
    systemd user unit.

  Both run over SSH without root, print exactly what needs root, check that the result works, and are safe to run
  again. Tested end to end in the sandbox: init 5 s, add-machine 6 s, then a run.
- Machines marked transient (the evening desktop) never get the run coordinator while another machine is there. In
  the sandbox: 0 of 4 coordinators on the idle transient agent, against 2 of 4 without the flag. Killing it mid-run
  caused no failover.
- With no usable agent, flock says why: agents of other protocols online (named), store unreachable, or
  certificate rejected. `fleet status` lists incompatible agents.
- A Fable review of round 2 found twelve problems; all fixed with tests (see "Review of round 2").
- A second Fable review, of round 3's own code, found thirteen more, mostly in running `init` and `add-machine` a
  second time (settings reset, a working Redis replaced, a stale agent counted as joined); all fixed with tests (see
  "Review of round 3"). The fleet protocol is now 3, because the placement filter is new.

Rounds 1 and 2:

- `flock agent` runs one Orleans silo per machine. It publishes the machine's live resources to a `MachineGrain`
  and pulls shards from the run's `RunGrain` while it has free slots and enough free CPU and memory.
- `flock test --fleet` is an Orleans client. It serves the snapshot to the agents over git's smart HTTP, so only
  missing objects travel; a one-line change costs about 570 bytes per agent. It receives their TRX files and writes
  the same `events.jsonl` as SSH mode, so `flock ui` works unchanged and now shows each machine's CPU, memory,
  transfer and the coordinator.
- Membership and run state live in Redis. Silo-to-silo, client-to-gateway, agent-to-client and everyone-to-Redis
  connections are mutual TLS with a CA that `flock fleet init` creates.
- A run survives: an agent killed, paused or restarted mid-shard; the agent that hosts the run's coordinator dying;
  agents joining and leaving repeatedly; and Redis restarting. Each of these was run in the sandbox, with numbers
  below.
- The scenarios turned up five real bugs, all fixed: a split brain after a paused silo woke up, events shown before
  they were persisted, Orleans 10 suppressing death votes for 36 s, a 30 s call timeout hiding failover, and NuGet
  breaking on a cache shared between containers.
- The real NEXT tests ran on the simulated cluster: 5,862 passed, 0 failed, with warm Postgres and Neo4j Enterprise
  per agent. NEXT's 240 MiB history went to each agent once; later runs fetched 2.1 KiB. It needed .NET 11, ffmpeg
  and Chromium on the agents, and more than 6 GB of memory for Cloud.Tests (see below).
- A Fable code review then found six more on paths the scenarios had not hit, all fixed with tests:
  - a renewal failing as an attempt ended could drop its result and kill the slot;
  - a draining machine kept counting as in the run;
  - a failed (non-conflict) Redis write left memory ahead of storage;
  - a stale activation could refuse a lease it had not seen;
  - lost-attempt requeues had no limit;
  - `Start` and `Collect` were not retried.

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
| `MachineGrain` | machine name | prefer-local (lives on its machine's silo, dies with it) | soft: last status, drain flag | the agent reports every 2 s: CPUs (cgroup-aware), CPU load, free memory, slots, busy slots, docker, dotnet, warm environments, runs; answers whether to drain |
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
   run (see "Code and results"). The agent locks a worktree, waits until the manifest and its blobs are in its store,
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
| A machine freezes (paused container, suspended laptop) | Same, once probes fail (connection-liveness suppression is turned off, see below) | Same. When it wakes up, its silo learns it is dead, the agent kills its attempts and starts a new silo |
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

## Decisions

Each decision with its reason. "Verified" means checked in this session against the Orleans 10.4.2 binaries
(decompiled), the docs XML in the packages, or a run.

1. **Orleans 10.4.2, inside the one `flock` tool.** It was the latest stable release on NuGet (2026-12-19). One
   package and one binary per machine: the agent needs the same host-side code as SSH mode (worktree locks, jobs,
   warm environment), and a separate agent package would only add a version to keep in step.
2. **Pull, not push.** Agents ask for work when a slot is free. That gives work stealing, lets late joiners take part
   without rebalancing, and keeps the resource decision local, where the numbers are fresh.
3. **No shard grain; leases in a persisted run grain.** The work has to run where the worktree and build are;
   placement cannot choose that. The run grain writes its state to Redis before every reply that changed it, so
   failover is "activate somewhere else and read".
4. **ETag conflicts and failed writes: reload, then re-apply or let the caller retry.** A paused silo can process the calls queued for it after it wakes up and
   before it learns that it is dead, so for a moment two activations exist. Storage ETags serialise them: whichever
   write loses reloads and re-applies its operation. Found by the pause scenario; covered by a test that writes
   behind the grain's back.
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
12. **Code transfer stays git, over HTTPS from the client.**
    - Kestrel runs `git http-backend` as a CGI with `GIT_PROTOCOL` passed through. Protocol v2 lets an agent fetch
      the unreferenced snapshot commit by SHA, and `uploadpack.allowAnySHA1InWant` covers v0 clients.
    - Upload-pack only: receive-pack is off, and `REMOTE_USER` is never set.
    - Agents fetch with `--no-tags` into their mirror and then set `refs/flock/last`, so the next negotiation has a
      base and only new objects travel. The client counts the bytes each fetch sent (`codeTransferred`).
    - A git bundle of missing objects would need the client to know what each agent has; fetch negotiation already
      does that.
    - Side note: SSH mode deletes `refs/flock/<runId>` after each run and keeps no base ref, so its pushes probably
      resend everything each time. Not measured, and not changed here.
13. **Results over the same endpoint.** Agents `PUT` TRX files to `/runs/<run>/results/<machine>/<file>.trx`. The
    machine must equal the common name in the caller's certificate, so an agent cannot overwrite another's results.
    Timings are computed on the client from the TRX files, as before.
14. **Mutual TLS everywhere, with a private CA.**
    - `flock fleet init` creates an ECDSA P-256 CA (10 years). `flock fleet cert <name> --san …` issues node
      certificates (2 years, server and client auth, `O=flock-fleet`, backdated a day for clock skew).
    - Orleans silos and gateways use `UseTls` with `RequireCertificate` both ways, and the validation callback
      accepts only chains to the fleet CA. The system trust store plays no part, and `AllowAnyRemoteCertificate` is
      never used.
    - Kestrel requires client certificates; Redis runs with `tls-auth-clients yes`.
    - Host names are not checked between silos, since home IPs change. git does check them when agents fetch from
      the client, so a client's certificate must list the names or addresses agents use (`--san`).
    - Details under Security below.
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
20. **The client's inbound port stays**; it can be chosen per run (`--advertise`, `--client-port`), see "The
    client's inbound port".
21. **A re-run keeps what is there; options override it.** `init` keeps the cluster id, name, TLS directory and every
    other key of `fleet.json`, and refuses a `--cluster-id` that differs from the file's. `add-machine` keeps the
    machine's slots, ports, advertise address, store and transient flag unless an option is given
    (`--transient false` undoes the flag). The alternative, options as the whole truth, silently reset hand-tuned
    machines whenever the owner re-ran the command to update flock, which is the documented way to update.
22. **Fleet protocol 3.** Run and fleet grains now carry a placement filter that reads silo metadata; a round-2 silo has
    neither, and how Orleans places such grains across mixed silos was not verified. A protocol bump puts old and new
    agents in separate clusters, and the diagnostics name the old ones.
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
    a project exactly. Proven on the sample (a class added later ran in the remainder shard) and on NEXT (below).
25. **Shard size from a fitted wall-time model, not class sums** (round 7). xUnit runs a project's classes in parallel,
    so NEXT's Cloud.Tests sums 6,196 s of class time but runs in about 430 s. Each run records, per shard, its wall
    time against the class time it held. The plan fits start-up plus rate to those samples (least squares, falling back
    to a plain ratio). It splits a project into `ceil(rate x class time / max(shardSeconds - start-up, start-up))` shards
    (default 240 s). Start-up counts inside the target, and a shard always gets at least as much work as start-up.
    The count uses the work alone, so it does not creep upward run after run. For NEXT's Cloud.Tests (49 s start-up,
    about 1,130 s of work, fitted from run 1 below) that is 6 shards, what round 5 chose by hand. The first default,
    120 s, gave 10. Only runs of flock's own
    plans replace the samples; a `--plan` run or a rerun only merges classes in.
26. **`flock test` picks the mode from what answers, not from a flag** (round 7). `flock test` reads the store's membership (one Redis round
    trip, up to 20 s when the store is down). It takes the fleet when an agent of its protocol is live, else
    hosts.json, else this machine. The first line names the choice and why the fleet was passed over. A silo killed
    without leaving still counts as live for up to 2 minutes (its last heartbeat). In that window `flock test` picks
    the fleet and then waits `--agent-wait` for it, as before. `--fleet`, `--ssh` and `--local` force a mode.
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
29. **Four client ports, 7480 to 7483, tried in order** (round 7), not a random free port. Agents behind the laptop's
    firewall can only reach ports the owner opened. A fixed, small range can be opened once, and covers the several
    agents (Orca workers) that may run `flock test` on one laptop at the same time. `--client-port` still pins one.

30. **Push over SSH, not a relay agent** (round 8). A relay agent would accept the client's `git push` and serve its
    fetches and results. That is a new server on one agent, a new port to open on it, and a new failure case: the
    relay dying mid-run. Pushing to every agent over SSH uses access the owner has already, adds no port anywhere, and
    an agent that dies takes nothing with it. It costs one SSH connection per agent per run (0.4 s for the sample) and
    one `scp` per TRX file. It needs the machines in machines.json, which `add-machine` writes. A machine set up by
    hand cannot take part in a push run: it waits 5 minutes for a push and leaves.
31. **New fleets push by default; existing ones keep pulling** (round 8). Push removes the laptop's firewall step
    and works behind any firewall, but it needs SSH to every agent, which a hand-made fleet may not have. So
    `fleet init` writes `"transfer": "push"` into a new fleet.json, and an existing file without the key keeps pulling.
    The fleet protocol went to 4, because an older agent would try to fetch from an empty URL; `flock test` updates
    registered agents before the run anyway.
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
    also how a worktree git made migrates without a rebuild (NEXT: 4,972 files, 0 written). Files a test leaves behind
    stay until a manifest deletes that path, where `git clean -fd` removed them before.
38. **Measure on the cluster's own counters** (round 11). Orleans meters every message (header plus body) per process;
    an agent's content grain reports its process's totals, so the client prints each machine's cluster traffic for
    the run, and `flock fleet traffic` shows it over any interval. Each machine also reports how long it waited for
    the code, wrote its worktree, and what NuGet restore downloaded. Redis' own `INFO stats` covers the store.
39. **Peers share NuGet packages and Playwright browsers, not Docker images** (round 11). The baseline put a cold
    machine's network cost in NuGet (3.9 GB for NEXT, per machine, from nuget.org), Docker images (about 3 GB) and the
    Playwright browser (120 MiB packed); code was 321 MiB and already came from a peer. Packages are immutable folders
    with a completeness marker, the repository's build says which it used, and a hard link offers them at no disk
    cost, so they share well. Docker images are per machine anyway, pulled once per image version, and could not be
    measured here (the sandbox's agents share one Docker daemon); a peer copy would be `docker save`/`load` of
    1.5 GB images. Done in round 12: decision 43.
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
43. **Docker images are streamed from a peer, `docker save` into `docker load`** (round 12).
    - *Not through the content store*: that would keep every image twice on both machines. The stream goes through grain
      calls in 1 MiB pieces (three images at once, a few pieces read ahead on both sides), so it needs no port, registry
      or root; a registry mirror would need the Docker daemon's configuration changed on every machine.
    - *Which images*: the agent listens to Docker's `create` events while it is in a run and notes the images of
      containers with Testcontainers' or Aspire's labels; for Aspire it also checks that the process that created the
      container carries `FLOCK_AGENT`, so somebody's own Aspire session on the laptop does not count. Containers started
      any other way (`docker run` in a script, compose) are not noted: the tests pull those images as before. Another
      Testcontainers run at the same moment on the same daemon would be noted too; the cost is one image too many.
      The list is per repository (`~/.flock/store/images/<repo>.json`), and an image unused for 30 days leaves it.
    - *Only images from a registry are offered*, never one built on that machine: elsewhere it would be somebody's old
      build under a current name. Docker 29 says which is which (`Identity`), the classic store by its registry digest;
      older containerd stores do not say, and offer nothing. A machine passes on what it got from a peer.
    - *An image that exists under the name is never replaced*, whatever its version, and platforms must match.
    - *Who waits*: the code, NuGet and the build do not; the warm environment and the first shard do, for at most five
      minutes. Any failure leaves the image to the tests' own pull; Docker keeps nothing of a load that broke off.
    - *Not shared*: images named by digest (Testcontainers' 2 MB ryuk), which Docker cannot load under a name.

## Scenario results

All on the sandbox: one laptop (24 CPUs, 61 GB) also running other workloads, Redis plus three agents (4 CPUs/6 GB/2
slots, 2/4/1, 1/3/1). Plans: the SSH sandbox's sample (6 shards whose tests wait 3 to 20 s, one planted failure that
passes on retry) and `plan-12.json` (every shard twice). Reproduce with `sandbox/fleet/scenarios.sh <name>`; logs
with times and the per-run analysis are in `sandbox/fleet/.state/results/<name>.log`.

Final run of the whole suite, on the final build (`sandbox/fleet/scenarios.sh all`, 2026-12-19 14:25 to 14:40).
Times are seconds from the run's start. Every run passed.

| Scenario | What happened | Numbers |
| --- | --- | --- |
| Normal run | The 6-shard sample on three agents | 24.7 s, 16 tests passed (1 flaky: the planted failure, retried on another agent with only the failed test); shards per agent 3 / 2 / 1 |
| Result matches SSH mode | The same plan in SSH mode (the client as its only host) and in fleet mode, both `--json` | Per shard passed/failed/skipped/flaky/outcome identical for all 6 shards; both exit 0 |
| Join mid-run | 12 shards started with agent-1 and agent-2; agent-3 started 5.8 s in | agent-3 joined at 6.9 s, fetched 383 B, built, ran its first shard at 13.2 s, and ran 2 shards; 45.5 s, 32 tests passed |
| Agent killed mid-shard | `docker kill agent-2` at 6.3 s while it ran `delivery-1` | Declared dead and requeued at 12.4 s (6.1 s), rerun on another agent; 63.3 s, 32 passed |
| Agent hosting the coordinator killed | `docker kill agent-1` (run grain and two shards on it) at 6.2 s | Run grain back on agent-2 at 12.3 s from its Redis state; both shards requeued; 89.6 s (only 2 slots left), 32 passed |
| Resource-aware placement | agent-1 (4 CPUs, 2 slots) loaded with 4 busy loops, 99 % CPU | Unloaded: agent-1 ran 5 of 12 shards. Loaded: 2 of 12, the first at 33.3 s after deferring 30 s (agent-2 4, agent-3 6); 42.9 s vs 73.1 s, because these sample tests only sleep (see risks). With the final rule (own shards counted at their share): 4 of 12, the first at 34.8 s, every one after the 30 s cap; unloaded 5 |
| Warm Aspire environment | `samples/aspire-env` twice on three agents, each with its own `flock-sample-postgres-<agent>` | Cold start earlier in the day: AppHost build + start 32.6 s on agent-1. In this suite, run 1 restarted the AppHosts (they had died with restarted agent containers; Postgres containers had stayed up): ready in 5.7 s and 6.8 s. Run 2: `envReused` on all three, whole run 5.7 s |
| Incremental transfer | Sample repo plus ~4 MB of generated sources (3.4 MB `.git`); agents' mirrors deleted first | Run 1: 1,238,231 to 1,238,291 B per agent (0.2 s). Run 2, one line changed in one file: 570 B per agent. Run 3, nothing changed: 570 B |
| Redis restart | `docker restart redis` 6.8 s into a 12-shard run | AOF reloaded in 0.09 s; no agent dropped; 44.6 s (normal), 32 passed |
| Agent paused | `docker pause agent-2` (the coordinator's machine) for 40 s | Coordinator back on agent-1 at 14.1 s, agent-2's shard requeued at 16.1 s (11 s after the pause); on unpause agent-2 learned it was dead and rejoined as a new silo 5.8 s later; 56.9 s, 32 passed |
| Joining and leaving repeatedly | agent-3 started, stopped (graceful), started, killed, started, all in one run | Graceful stop: its attempt handed back 0.2 s later. Kill + restart: the new silo's `Join` requeued the old attempt at once (36.0 s), before Orleans noticed. 52.1 s, 32 passed |
| Drain | `flock fleet drain agent-1` at 6.7 s | agent-1 finished its 2 running shards and left at 22.9 s; 72.9 s, 32 passed |
| Version and certificate mismatch | A `rogue` agent with a certificate from another CA, and `agent-p2` (fleet protocol 2) | rogue: `AuthenticationFailure` at Redis, never in the membership; keeps retrying with backoff. agent-p2 formed `sandbox-p2` in the same Redis; `fleet status` (protocol 1) shows 3 of 3 machines; the run used only protocol-1 agents |
| TLS on every port | `openssl s_client` with no certificate, a foreign one, and a fleet one against Redis, a silo, a gateway and the client's git/results port | Only the fleet certificate accepted, on all four ports |

## NEXT on the simulated cluster

The real NEXT tests on the sandbox, to see what it takes. Nothing was committed in NEXT. The trial used a local
clone (`sandbox/fleet/.state/client/work/next`, branch `next-plan-only` at `1e78a2921`) with one uncommitted
change: its test AppHost (`src/tests/Leagues.Tests.AppHost`) adds `FLOCK_AGENT` to its container names and offsets
its two fixed host ports per agent. Without that, the agents sharing this machine's Docker daemon would have adopted
the owner's own warm `flock-next-postgres` and `flock-next-neo4j`, which were running here. The plan came from
NEXT's own `test-projects.py --plan-only --environment …`. Agents: agent-1 (4 CPUs) and agent-2 (2 CPUs).

What it took:

- **.NET 11.** NEXT targets `net11.0`; the image has SDK 10. `FLEET_DOTNET=~/.dotnet` mounts the host's 11.0.101 SDK
  into the agents and sets `dotnet` in their `fleet.json` (on real machines: `flock hosts setup` or `dotnet` in
  `fleet.json`). Generating the plan needs a restored solution (`IsTestProject` is empty before restore) and, for
  `--shard-project`, a Release build.
- **Machine prerequisites.** Run 1 had 31 failures, all video tests: `ffmpeg` missing (26) and Playwright's Chromium
  missing. The sandbox image now has ffmpeg and Chromium's libraries, and `FLEET_PLAYWRIGHT` shares the host's
  browser cache. flock does not know about such tools; `machineStatus` could report them and plans could require
  them (not built).
- **Memory.** With video encoding, Cloud.Tests needs more than 6 GB. In run 2 the kernel's out-of-memory killer hit
  processes inside both agents (4 and 6 GB limits; `VBCSCompiler` among them), and xUnit reported a
  `TestPipelineException`. The agent now says so in the attempt's output when the OOM-kill counter of its cgroup (or
  the machine) moved during a failed attempt. With 11 GB per agent there were no kills.

| Run | Setup | Result |
| --- | --- | --- |
| 1 | 6 GB / 4 GB agents, no ffmpeg | First fetch 241.6 MiB per agent in about 5 s. Environments (Postgres + Neo4j Enterprise) cold in 41 s and 47 s. Cloud.Tests built in 90 s and 115 s. 5,831 passed, 31 failed (ffmpeg, Chromium), 468 s |
| 2 | with ffmpeg, one new comment-only file | Fetch **2.1 KiB** per agent. Environments back in 9 s and 19 s (the AppHosts had died with the restarted agent containers; the persistent containers had not). Cloud.Tests aborted by OOM kills twice |
| 3 | 11 GB agents | Fetch 2.1 KiB; environments 12 s and 19 s; **5,862 passed, 0 failed, 12 skipped, 547 s**. Cloud.Tests alone: 431 s on agent-1; agent-2 idle once it had built, because the plan had no estimates and Cloud.Tests was one shard |
| 4 | Cloud.Tests split in 3 (`--shard-project Cloud.Tests=3`), one slot per agent | Fetch 89.1 KiB (the new plan file). 5,862 passed, 0 failed, **565 s**. Shards 250 s and 209 s on agent-1, 291 s on agent-2: not faster than run 3, because each shard pays Cloud.Tests' heavy start-up again, only two slots ran them, and building takes about 105 s of every run. The planner had no class timings ("0 historical class timings") |

What this says about NEXT on a fleet: the mechanics work end to end (a 240 MiB repository, .NET 11, warm Postgres and
Neo4j Enterprise per machine, 5,862 tests, retries of partial failures), and the incremental transfer is what makes
repeated runs cheap. Getting faster than one machine takes more slots than this laptop can give (memory), shards
sized from real timings, and machines that already have ffmpeg, Chromium and enough memory.

## Fleet vs SSH mode on the same laptop

Same NEXT commit, same 11-shard plan with timings and the owner's shape (Cloud.Tests in 6, Profiles in 2,
estimates from 614 + 60 class timings of earlier laptop runs), 3 slots, warm environment, same flock build.
- **SSH mode:** the laptop as its own local host.
- **Fleet mode:** the laptop as a native `flock agent` (systemd user unit, full CPU) with Redis in a container; the
  client is on the laptop too.

Runs were interleaved, because the laptop was shared with other sessions' NEXT suites, Neo4j and ReSharper, at a
load average of 60 to 140 on 24 cores. That load also explains why every run is about twice the 262–266 s the owner
measured on an idle laptop: the shards alone took 656 slot-seconds then and 1,220 to 1,585 now.

| Run | Wall | Load at start | Until joined | To first shard (builds) | Shards (slot-seconds, utilisation) | Hand-over gaps | Tests |
| --- | --- | --- | --- | --- | --- | --- | --- |
| SSH 5 | 525 s | 85 | 0 s | 44 s (35 s) | 481 s (1,380, 96 %) | 0.09 s mean | 5,860 passed, 2 failed |
| fleet 5 | 570 s | 112 | 2.3 s | 47 s (45 s; fetch 107 KB in 0.1 s) | 522 s (1,517, 97 %) | 0.07 s mean | 5,860 passed, 2 failed |
| SSH 6 | 614 s | 141 | 0 s | 46 s (36 s) | 567 s (1,585, 93 %) | 0.09 s mean | 5,860 passed, 2 failed |
| fleet 6 | 456 s | 88 | 3.1 s | 41 s (38 s; fetch 107 KB in 0.1 s) | 414 s (1,220, 98 %) | 0.07 s mean | 5,860 passed, 2 failed |

| SSH 7 | 323 s | 33 | 0.1 s | 38 s (20 s; environment restarted, 30 s) | 284 s (834, 98 %) | 0.03 s mean | 5,860 passed, 2 failed |
| fleet 7 | 301 s | 32 | 2.4 s | 16 s (13 s; fetch 107 KB) | 285 s (851, 100 %) | 0.06 s mean | 5,860 passed, 2 failed |

(The 2 failures are the same `ContentExportAppendRenderingTests` cases in every run, as in the owner's baseline.)

Pair 7 ran when the laptop had quietened down (load 32): **shard execution was the same in both modes, 284 s against
285 s**. Fleet mode's wall time was 22 s lower only because SSH mode had to restart its environment (I had torn it
down earlier). Both are close to the owner's 262–266 s on an idle laptop.

- **What fleet mode costs.** About 2 to 5 s until the agent joins (it looks for new runs every 2 s), and 0.1 s to
  fetch the delta. Hand-overs between shards are as fast as SSH mode's (0.07 vs 0.09 s), and slots stay 97 to 98 %
  busy.
- **Where the time goes.** 93 to 98 % of every run is test execution, the rest building and starting. That part varies
  with machine load far more than with the mode: the two modes' means (570 s and 513 s) are within the noise.
- **A trap found on the way: scheduling class.** SSH mode runs the local host's jobs as children of the client, so
  they inherit its scheduling. Started from this tool's shell (`SCHED_IDLE`), SSH runs took 843 to 1,122 s, because
  under load they only got idle CPU time. The fleet agent runs as a service under `SCHED_OTHER`. The table's runs
  started both clients through `systemd-run --user`. Practical point: start `flock test` from a normal shell, and run
  agents as services.
- **Restart mid-run.** In one run the agent was restarted (to move its flock home) while preparing. It left the run,
  rejoined as a new silo, fetched and built from scratch, and the run passed: 669 s.

## Mixed fleet: the laptop as a real agent plus simulated machines

The laptop ran `flock agent` natively, installed with `flock fleet install-agent --start` as a systemd user unit (no
root): 3 slots, all 24 CPUs, its own flock home, Redis in a container. agent-1 (4 CPUs, 1 slot, with ffmpeg and the
Playwright Chromium cache) and agent-3 (1 CPU, 1 slot, no Chromium cache) ran as sandbox containers. The plan was the
timed NEXT plan with `requires` on the Cloud.Tests shards (`ffmpeg`, `~/.cache/ms-playwright/chromium_headless_shell-*`).

| Run | Wall | Load at start | What happened |
| --- | --- | --- | --- |
| mixed 1 (agent-1 and agent-3 cold) | 543 s | about 50 | 5,862 passed, 0 failed. agent-3 joined reporting it lacks the Chromium cache and got no Cloud.Tests shard. agent-1 and agent-3 fetched 241.6 MiB each (8 to 10 s) and started their environments (73 s, 109 s) |
| mixed 2 (warm) | 460 s | 43 | 5,862 passed, 0 failed. Every machine reused its environment (fetch 104.7 KiB each). Cloud.Tests built in 4 to 9 s on every machine. Cloud.Tests shards ran on the laptop and agent-1; agent-3 ran the two Profiles shards. 88 % slot utilisation; hand-over gaps 49.5 s in total, from the deferral flaw described under decision 10 |
| mixed 3 (warm, final deferral rule) | 273 s | 13 | 5,862 passed, 0 failed. Hand-over gaps 18.7 s in total (mean 2.7 s, from 6.2 s); 90 % slot utilisation; agent-3 ran the small shards and one Profiles shard, never a Cloud.Tests shard |

After the trial the unit was disabled and removed, and the trial's environments, containers and flock homes deleted;
the owner's own `~/.flock/NEXT` environment was never touched (the trial used the repo name `NEXTtrial` and suffixed
container names).

On one shared laptop the mixed fleet adds slots, not CPUs, so it shows placement and requirements at work, not a
speed-up. The agents also compare different things here: the native agent reports the whole host's free CPU, the
containers their own cgroup's. On separate machines both mean the same thing.

## Builds on later runs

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

## Required tools

A plan can declare the tools its shards need (`requires`, at the top level or per shard; [plan-schema.md](plan-schema.md)):

- a command on `PATH` (`"ffmpeg"`);
- or a path, optionally ending in a glob (`"~/.cache/ms-playwright/chromium-*"`).

When it joins a run, an agent checks the plan's requirements and tells the run grain which ones it lacks. The run grain
never hands such a machine a shard that needs one, and a retry no longer waits for a machine that could not run it
anyway. `machineStatus` events and `flock fleet status` list each machine's checked tools (`!ffmpeg` when missing).
When the machines in a run cannot take any of the queued shards, the client warns, naming the tool, and gives up after
`--agent-wait`, unless a machine that has it joins. This changed the grain interface, so the fleet protocol is now 2.

## Transient machines: coordinators stay off them

A machine that comes and goes (the evening desktop) says so in its `fleet.json` (`"transient": true`, or
`add-machine --transient`). Its silo carries that as Orleans silo metadata. The run and fleet grains have a placement
filter, `[PreferStableSilos]` (`StablePlacement.cs`, on Orleans' placement-filter API, marked experimental in
10.4 as ORLEANSEXP004), which offers the resource-optimized director only non-transient silos when there are any,
and falls back to transient ones when nothing else is online. Shards still run on transient machines as on any
other; only the coordinator avoids them, so a desktop shutting down costs its shards a requeue but never moves the run.
`flock fleet status` marks transient machines `online*`.

Decision: a custom filter rather than Orleans' `PreferredMatchSiloMetadataPlacementFilter`, which prefers silos
matching the metadata of the silo making the decision: a call arriving at the desktop would prefer the desktop.

Sandbox (`scenarios.sh transient`): agent-1 and agent-2 half loaded with busy loops, agent-3 idle, four runs each.

| agent-3 | Coordinators of 4 runs |
| --- | --- |
| not transient | agent-3 2, agent-1 1, agent-2 1 (resource-optimized placement likes the idle machine) |
| transient | agent-1 4 |

Killing transient agent-3 while it ran a shard: its shard went back to the queue after 4.7 s, the run passed (57 s,
32 tests), and the coordinator activated once, at the start: no failover.

## When no agent shows up: diagnostics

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

## Setting up the CA machine and the store: `flock fleet init`

```sh
flock fleet init --advertise 192.168.178.91 --store-ssh stefan@<always-on host> [--cluster-id home] [--store-port 6390]
```

On the machine that keeps the CA (the laptop) it:
1. creates the CA, or keeps an existing one;
2. over SSH on the always-on host, issues Redis a certificate, writes it to `~/.config/flock/redis/`, and runs
   `redis:8.0.2-alpine` in Docker with mutual TLS, AOF on `~/.config/flock/redis/data` and `--restart unless-stopped`,
   bound to the host's address;
3. gives this machine its certificate and `~/.config/flock/fleet.json`, keeping settings already tuned there;
4. checks that the store answers with this machine's certificate, and fails if not.

Docker missing or not usable by the user, and the firewall ports, are printed as root steps (also when a firewall is
installed but its state cannot be read without root, as with `ufw status`). Running it again:
- keeps the CA, both certificates (unless the key no longer matches) and every setting in `fleet.json`, comments
  allowed; `--cluster-id` and `--name` default to what the file says, and a different `--cluster-id` is refused before
  anything changes;
- leaves a running Redis alone when image, port, bind address, CA and certificate are unchanged (a container label
  records them); otherwise it pulls the image first, so a failed pull never takes a working store down, and only
  then replaces the container. The data directory stays either way.

Plain `flock fleet init` without these options still only creates the CA.

Sandbox (`scenarios.sh bootstrap`), a fresh "laptop" with its own HOME and an SSH machine with Docker:
- `init` took 5 s: CA, Redis on the target at 6391, the laptop's certificate and fleet.json, and "store: answers".
- `add-machine target` took 6 s, and the target joined.
- `fleet status` showed it online.
- `init` again kept everything.
- A run on the new fleet fetched 1.2 MiB and ran all six shards.

After the round-3 review fixes (same scenario, 19:20): `init` 4 s; `add-machine` 6 s, joined; `init` again without
`--cluster-id` and `--name`: "Redis … already running, left alone", certificate kept, `fleet.json` unchanged; `init
--cluster-id other`: refused ("is for fleet 'boot', not 'other'"); a run: 16 passed, 0 failed in 39 s.

One sandbox detail: the target uses the host's Docker socket, so the bind mounts it asks for resolve on the host; its
user's home is therefore a host directory mounted at the same path. On a real server Docker is local.

## Code and results: content stores over the cluster

Since round 10 (fleet protocol 5) code and results travel over the cluster's own connections, as content-addressed
deltas. Before that, agents fetched the snapshot with git from an HTTPS port on the laptop (7480), or the laptop
pushed it into a `mirror.git` on each agent over SSH and copied the TRX files back with scp. Both are gone, with the
client port, `--push`, `--client-port` and `"transfer"` (old flags and keys are ignored with a note).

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
  from the server. Only the manifest goes from the laptop to each machine.
- **Worktree.** The agent waits until the manifest and every blob are in its store (giving up after 5 minutes without
  a byte arriving), then writes `wt-N` from it. A file unchanged since flock wrote it (same id, size and timestamp,
  recorded in `wt-N.state`) is left alone, so builds stay incremental; one a test changed is put back; a path that
  left the manifest is deleted; build output and other files that were never in a manifest stay. Symlinks are never
  written through. A worktree git made (before protocol 5) is migrated on its first run: its tracked files are
  compared by content, so nothing is rebuilt, and its `.git` link is removed (`mirror.git` stays for SSH mode).
- **Results.** The agent puts each TRX into its store and reports its id; the client reads it from that machine's
  grain into `.flock/runs/<run>/<machine>/`. The only thing that comes from the agent is a hex id and a plain file name.
- **Store collection.** At most hourly, after a worktree is written, blobs that no worktree holds and that nobody
  used for a day are deleted.

The laptop listens on no port and needs no SSH for a run: every connection it makes goes out (Redis, the gateway).
SSH stays for `add-machine`, `update` and `doctor`. SSH mode (hosts.json) still pushes with git and checks out.

Measured on the sandbox (round 10):

| Scenario | Result |
| --- | --- |
| `transfer`, run 1: three agents with empty stores, sample with 4 MB of generated sources (411 files) | agent-1: 4.6 MiB from the client in 0.1 s; agent-2 and agent-3: 4.6 MiB each **from agent-1**, 31 KiB (the manifest) from the client. In total 4.7 MiB from the client, 9.2 MiB between machines. 16 passed |
| `transfer`, run 2: one line changed (uncommitted) | 2 blobs per machine (the file and the manifest): 43 KiB from the client to the first, the file copied from it by the others. agent-1 wrote 1 file and left 410 unchanged; built in 1 s. 16 passed |
| `transfer`, run 3: nothing changed | "up to date (412 files already there)" on every machine; 0 B sent. 16 passed |
| `peers`: agent-3 joins mid-run with an empty store, one uncommitted change | agent-3: 4.6 MiB from agent-1, 31 KiB from the client. 32 passed |
| `join`, `kill`, `security` | 32, 32 and 16 passed; the TLS probe accepts only fleet certificates on Redis, silo and gateway ports |
| NEXT, plain `flock test` (`.flock.json`, 11 shards), agent-1 with a worktree git had made, agent-2 with none | Snapshot 4,972 files, 321.5 MiB. agent-1: 321.7 MiB from the client in 2.4 s, then **0 files written, 4,972 unchanged** (the migration), Cloud.Tests built in 5 s. agent-2: **321.1 MiB from agent-1** in 3.8 s, 587 KiB from the client, all files written, Cloud.Tests built cold (112 s for the first project). **5,862 passed, 0 failed, 12 skipped, 516 s** (517 s wall) |
| NEXT again, one line added to a Cloud.Tests file (uncommitted) | Each machine: 2 blobs missing, the file and the manifest (587 KiB raw, Brotli on the wire); 1.1 MiB from the client in all, 396 B between machines. Both warm environments reused; Cloud.Tests recompiled (27 and 35 s, the change is in it), the other projects 0 to 3 s. **5,862 passed (1 flaky, retried), 0 failed, 624 s.** Slower than run 1 for a reason outside the transfer: the planner, now with run 1's timings, made 7 shards instead of 11 (Cloud.Tests in 3, 249 to 307 s each), and one of them was retried whole |

## Networking (round 11)

Where a run's network time and bytes go, per machine, and what changed. Measured with `scenarios.sh network` (cold:
empty content stores, worktrees and NuGet folders; warm: nothing changed; daily: one line changed) and
`scenarios.sh peercache`, on the sandbox (one laptop, agents as containers on its loopback and Docker daemon) and on
NEXT (agent-1 4 CPUs/2 slots, agent-2 2 CPUs/1 slot, 11 GB each). The laptop's internet reached nuget.org at roughly
60 MB/s and Playwright's CDN at about 16 MB/s that night. Every run reports its own numbers now: per machine a
`prepared:` line (code wait, worktree write, NuGet downloaded and copied from a peer) and its cluster traffic, then the
client's own traffic and result bytes; `flock fleet traffic` shows any interval.

**Baseline** (the start of the round, `6aff3e6`; code and results already went over the cluster, round 10):

| | Sample, 3 agents | NEXT, 2 agents |
| --- | --- | --- |
| Cold run, wall | 34 s | 847 s |
| Code from the laptop / between machines | 4.7 MiB in 0.1 s / 9.2 MiB | 321.7 MiB in 2.8 s / 321.1 MiB in 4.3 s (about 150 MiB each on the wire, Brotli) |
| NuGet from nuget.org | 109 MiB per agent (328 MiB) | **3,901 MiB per agent (7.8 GB)**; first build with restore 148 and 173 s |
| Docker images (not pulled: the sandbox shares the host's daemon) | none | about 3 GB unpacked per new machine (944 MiB to download, measured in round 12): neo4j enterprise 1.56 GB, postgres 18.3 647 MB, postgres 16 alpine 420 MB, minio 216 MB, ryuk |
| Playwright browser | not required | 120 MiB download, 273 MB installed, 7.5 s from the CDN |
| Results back | 34.6 KiB | 11.3 MiB TRX (about 1.5 MiB on the wire) |
| Cluster traffic, client | 1.5 MiB sent | 148.9 MiB sent, 2.9 MiB received |
| Redis, in plus out | 427 KiB | 6.0 MB |
| Warm run, wall / code / Redis | 29 s / 0 B / 425 KiB | 684 s / 0 B / 7.2 MB; per agent at most 4.5 MiB in 11 min (about 5,000 messages)¹ |
| Daily run (one line), wall / code from the laptop | 25 s / 94 KiB | 509 s / 1.15 MiB (two 587 KiB manifests); Cloud.Tests rebuilt in 30 s |

¹ The baseline's traffic figures count message headers twice and add the process's lifetime header total (review
finding 2), so they are upper bounds; the final figures are right. Wall times of NEXT runs differ mostly by the plan
(shards from earlier timings) and retries, not by the network.

Before round 10 (git, from earlier rounds): a NEXT agent's first fetch was 241.6 MiB in about 5 s and each further
run about 2 KiB, from the laptop's port 7480 to every machine separately; a push fleet ran one `git push` over SSH per
machine (0.4 s for the sample) and one `scp` per TRX file.

So on a warm or daily run the network is a rounding error next to the tests. The cost is a new or wiped machine:
packages, images and browsers from the internet, several GB, while its code takes seconds.

**Changes, one commit each:**

| Change | Before | After |
| --- | --- | --- |
| Instrumentation (`6aff3e6`, `e454f96`) | numbers by hand | per-machine `prepared:` and traffic lines in every run; `flock fleet traffic` |
| Peer bytes in the UI's transfer figures (`1be4089`) | a machine that copied from a peer showed 31 KiB | total received, with the peers' share |
| Wake-on-LAN, off by default (`e3c4d75`) | a sleeping desktop stays out of the run | `flock fleet wake`; `"wakeOnRun": true`; `scenarios.sh wake` sees the 102-byte packet |
| The manifest from a peer (`0c645d9`) | 587 KiB per machine per run from the laptop | once per run; the others copy it. NEXT daily: 587.6 KiB from the laptop instead of 1.15 MiB |
| NuGet and Playwright from peers, faster peer copies (`1711f69`) | NEXT, a machine with an empty NuGet folder: 3,901 MiB from nuget.org | **6.3 MiB from nuget.org**, 3.64 GB from agent-1 in 47.6 s with one lane, 15.0 s with four; the browser from agent-1 in 7.8 to 23.2 s |
| Review fixes (`36193a4`) | | see "Review of round 11" |
| The warm environment's AppHost packages in the offer (`39f9f1b`) | a reused environment's packages missing from the offer | read from `env/*/bin/*.deps.json` too |
| Every inventory before the client sends (`69f8933`, `bc8803a`) | a new machine that joined a moment before the one that had it all got 321.7 MiB from the laptop | at run start the client takes the inventory of every online agent, joined or not, and waits up to 5 s for it; the new machine copies from the other (tested; sample: 4.6 MiB from agent-1, 0 from the laptop) |

**Final comparison** (same scenarios):

| | Baseline (`6aff3e6`) | Final (`bc8803a`; sample cold, warm and daily on `69f8933`) |
| --- | --- | --- |
| Sample cold, 3 agents all new at once | 34 s; code 4.7 MiB from the laptop once; NuGet 109 MiB per agent from nuget.org | 36 s; code 4.6 MiB from the laptop once (agent-3 from it, agent-1 from agent-3, agent-2 from agent-1); NuGet 190.6 MiB per agent from nuget.org (nobody had them yet; the sample's packages grew with the UI branch) |
| Sample, a new machine next to one that has run it | not measured | 33 s; code 4.6 MiB **from agent-1**, nothing from the laptop; NuGet **0 B** from nuget.org, 190.6 MiB from agent-1 in 0.9 s |
| Sample warm / daily | 29 s / 25 s; daily 94.4 KiB from the laptop | 27 s / 27 s; daily **31.8 KiB** from the laptop (63.7 KiB between machines) |
| NEXT, a new machine next to one that has run it | as cold: code 321.7 MiB, NuGet **3,901 MiB** from nuget.org, first build with restore 173 s, prepared after 3:37 | 750 s, 5,894 passed; code 321.7 MiB **from agent-1** in 3.3 s (it joined 2 s before agent-1), nothing from the laptop; NuGet **794.7 KiB** from nuget.org, 3,900.5 MiB from agent-1 in 17.0 s; first build 102 s; prepared 2:39 after joining; browser from agent-1 in 23.2 s (during the test start; the CDN took 7.5 s alone) |
| NEXT warm | 684 s; per agent at most 4.5 MiB¹; Redis 7.2 MB; results 10.4 MiB | 471 s; per agent 0.6 to 2.3 MiB; Redis 0.9 MB; results 9.3 MiB |
| NEXT daily (one line) | 509 s; 1.15 MiB from the laptop | 645 s; **587.6 KiB** from the laptop, the second machine copies the manifest and the file from the first |
| Idle-ish cluster traffic during a run | | 2.5 to 3 KB/s per agent, about 8 messages/s (`flock fleet traffic`) |

How the peer caches work: after an agent built a repository, it records the package folders the repository used (the
libraries and download dependencies of every `obj/project.assets.json`, plus folders that appeared during its builds,
which covers MSBuild SDK packages) and offers them as a manifest whose blobs are hard links into its content store, so
the offer costs no disk. A machine about to build the same repository asks its online peers, copies the folders it
lacks (4 parallel lanes, 20 s calls that resume) and installs each one whole: built in a temporary folder next to its
place, then moved there; a folder that exists, complete or not, is never touched (a restore may be writing it). Restore
then downloads only what no peer had. A required Playwright browser (`~/.cache/ms-playwright/<browser>-<build>`) comes
the same way from any peer that has that exact folder, before Playwright's CDN; nothing else of a peer's home is ever
offered. With a fast internet line the gain is in bytes more than in time; on a slower line, or several machines at
once, it is in both.

### Docker images (round 12)

`scenarios.sh images`: two agents with a Docker daemon each (Docker in Docker), a repository whose two test classes use
Testcontainers with postgres 18.3 and 17.5-alpine. One laptop, other sessions running (load 47 to 75 on 24 CPUs).

| | From the registry | From the other agent |
| --- | --- | --- |
| The scenario's two images (262 MiB) | 16.1 s, one after the other | 4.2 and 5.9 s, while it built; agent-2's daemon pulled nothing |
| Each shard, images missing / there | 19 to 23 s, pull included | 6 to 9 s (run 3: agent-2 alone, on the copied images; 2 passed) |
| NEXT's images: neo4j 5.26.8 enterprise, postgres 18.3, postgres 16-alpine, minio (944 MiB) | 39.4 s, three at a time | 20.3 s, three at a time |

Each agent process stayed below 350 MB. The copy goes over loopback here: on a gigabit LAN 944 MiB take at least 8 s,
and on slow Wi-Fi with a fast internet line the registry can win. `samples/aspire-env` and `samples/aspire-testing`
(Aspire's containers) each noted exactly `postgres:18.3`, with another Aspire session's Grafana, Loki and others on the
same daemon.

## One command per machine: `flock fleet add-machine`

Run on the machine that holds the fleet CA (and its own `fleet.json`):

```sh
flock fleet add-machine desktop --ssh stefan@192.168.178.71 --slots 2 --transient
```

Over SSH, without sudo, it:
Before touching the machine it checks this one: the CA, its own certificate (needed to check the join) and a flock
build it can copy. Then:
1. looks at the machine (user, systemd user manager, linger, firewall, installed flock, existing certificate and key,
   its current `fleet.json`);
2. issues its certificate (keeps a valid one from this CA with every requested name, when the key is there and
   matches) into `~/.config/flock/fleet/` (0700, key 0600);
3. checks .NET as `flock hosts setup` does and installs an SDK into `~/.dotnet` when none fits;
4. copies the running flock to `~/.local/share/flock/app.new` (skipped when the same build is there) while the old
   agent keeps running;
5. writes `~/.config/flock/fleet.json` from this machine's (cluster id, store, client port) and what the machine's
   file already says, with the dotnet it found;
6. stops the running agent and waits until it is gone, swaps the new flock in, and starts the agent as a systemd user
   unit; where there is no systemd user manager (containers), it starts the agent detached and says it will not
   survive a reboot;
7. prints, without running them, the commands that need root: `loginctl enable-linger`, the firewall ports (firewalld
   or ufw, or both when a firewall is installed but unreadable without root), docker;
8. waits until the machine is online with a status reported after the restart (so the agent it just stopped, still
   listed until membership drops it, does not count) and prints it. Without linger it warns that the agent stops
   once nobody is logged in there.

Running it again changes nothing that is already right and restarts the agent. Options: `--san` (more names or
addresses for its certificate), `--advertise` (default: the first `--san` IP, else what its `fleet.json` says, else the
SSH host), `--slots`, `--silo-port`, `--gateway-port`, `--transient [false]`, `--redis` (the store as that machine
reaches it; required when this machine's store address is a loopback one), `--dir` (the CA), `--join-wait`. Without
an option, what the machine's `fleet.json` says stays.

Tested in the sandbox against an SSH machine (the SSH sandbox's image, sshd on port 2222, no systemd, no docker),
driven from the client container (`scenarios.sh add-machine`):

| Step | Result |
| --- | --- |
| First run | certificate issued, flock copied, .NET found (SDK 10.0.405), fleet.json written, agent started detached; root steps printed (docker, no systemd); joined; exit 0 after 6 s |
| Second run | "certificate: present and valid, kept", "flock: same build already installed", agent restarted, joined; exit 0 after 8 s |
| `fleet status` | `target` online next to agent-1 |
| Sample plan, `--host target` | ran all 6 shards there (fetch 1.2 MB, build 5.9 s); 15 passed, 1 failed: the planted failure, whose marker lives in a volume this machine did not have yet (now mounted) |
| After the review fixes: first run with `--slots 2 --silo-port 11131 --gateway-port 30031 --redis 127.0.0.1:6390` | joined; exit 0 after 5 s |
| Second run with none of those options | kept 2 slots, ports 11131/30031 and the store (its `fleet.json` unchanged in those keys), certificate kept, same build, restarted, joined; exit 0 after 6 s |
| Sample plan, `--host target` | 16 passed, 0 failed in 40.9 s, all 6 shards on `target` |

Two sandbox details this needed: the node image now carries `openssh-client`, and its entrypoint gives the container's
uid a passwd entry whose home is `$HOME` (OpenSSH reads `~/.ssh` from the passwd entry, and Ubuntu's own uid-1000 user
pointed elsewhere).

## Running an agent as a service

`flock fleet install-agent [--start]` writes `~/.config/systemd/user/flock-agent.service` for the running flock and
this machine's `fleet.json`, runs `systemctl --user daemon-reload`, and with `--start` enables and starts it.
`--print` only prints the unit; `samples/flock-agent.service` is the template. No root is needed. Logs go to
`journalctl --user -u flock-agent`, and `loginctl enable-linger $USER` keeps the agent running without a login.

Keep an agent's flock home outside any other repository. `dotnet test` looks for `global.json` in parent
directories, and a native agent whose flock home sat inside the Flock checkout picked up Flock's own `global.json`,
which selects Microsoft.Testing.Platform; it then refused NEXT's VSTest projects in under a second.

## CI

`.github/workflows/ci.yml` builds and runs both test projects on every push. Every test has a hard limit:
- each async test has `Timeout = 120 s` (`TestTimeout.cs` in both projects);
- each test assembly runs under Microsoft.Testing.Platform's `--timeout 5m`;
- the step under `timeout-minutes: 10`, and the job under 20.

Two fixes came out of CI:
- **The cgroup CPU test was environment-dependent.** It compared the monitor's clock with the test's own and failed
  on a loaded GitHub runner (0.755 against an expected 0.8–1). The resource monitor now takes an injectable clock,
  and the test is exact.
- **Run 50498435078 was not hung.** It showed `in_progress` when someone looked, and completed green in 59 s.

## Warm environment: containers of Aspire 13's detached DCP

`flock env down --purge`, and the purge when an AppHost changes, remove the persistent containers flock recorded for
an environment. The recording matched a container's creator PID (Aspire's label) against the AppHost's session,
which held when DCP ran in that session. Aspire 13.6.5 starts DCP with `--detach`:
- it runs in a session of its own, reparented to the user's systemd;
- the creator is `dcp run-controllers`, a child of `dcp start-apiserver --monitor <AppHost pid>`.

So nothing was recorded, and `--purge` removed nothing, in SSH mode too. flock now walks up from the creator a few
parents, looking for the AppHost's session or `--monitor <AppHost pid>`. A test fakes the detached DCP; the rule
was checked against live containers of three agents and the owner's untouched `flock-next-*` containers.

## Review of round 2 (Fable, on `fad536f..` the round-2 head)

A Fable review read the round-2 diff: deferral, required tools and protocol 2, install-agent, incremental builds and
detached-DCP tracking. Every finding was taken; each fix has a test.

| Finding | Fix |
| --- | --- |
| The deferral reserved a full share for an attempt that just ended, so a single-slot agent deferred after every shard (the opposite of what the docs claimed), and the "better" machine might have no free slot | `CpuLeftForAShard` subtracts only load beyond what running and just-ended shards explain; a better machine must have a free slot |
| Missing tools split across machines (one lacks `a`, the other `b`) gave no reason; a stale reason survived a recovery | The page reports, per unplaceable shard, every tool that kept a machine from it; the client clears the reason when work moves again |
| A machine lacking a tool every shard needs still joined, fetched, built and waited | `Join` refuses it with `hostSkipped` naming the tool |
| Unit file values unquoted: spaces, `%` and `$` broke `ExecStart` and `Environment` | Every value quoted; `%` doubled; `$` doubled in `ExecStart` (where systemd substitutes); `add-machine` fills real paths and refuses ones systemd would read differently |
| `install-agent --start` left a running unit on the old file; reload result ignored; no `systemctl` threw | enable, then restart; reload checked; missing systemd reported |
| Tool matching: globs in a non-final segment never matched, `?` was literal, bare `~` was missing, stale results reported forever | The plan rejects globs outside the last segment and `~user/`; `?` is a glob; `~` is the home directory; tool results older than the cache period are dropped |
| `RawCpuLoad` computed but unused | Removed |
| With systemd's default `KillMode=control-group`, stopping or restarting the agent killed its warm AppHosts | `KillMode=process`: the agent kills its own jobs; AppHosts outlive it. Accepted cost: if the agent crashes, a running `dotnet test` keeps running until it ends; the run has already requeued it |
| The unit set no `PATH`, so a dotnet in `~/.dotnet` or tools found in the installing shell were missing under the user manager | The unit carries the install-time `PATH` (and `add-machine` puts the dotnet directory first) |
| The AppHost build lacked the incremental-build properties | Added. Accepted cost: the two properties are global, so they override a test or AppHost project that sets them itself; tests have no use for the commit hash |
| The DCP ancestor walk widened pid-reuse false positives | A creator whose process started after the container was created is skipped. Found while testing: `ps -o lstart` is localised (German on these machines) and `date` could not parse it, so the start comes from `/proc` |
| The fake detached DCP waited only 2.5 s and left a `sleep` behind | 10 s, and the fake kills it on exit |

## Review of round 3 (Fable, on `e9e631b..1143959`)

A second Fable review read round 3's own code: `add-machine`, `init --store-ssh`, the diagnostics, the placement
filter. All thirteen confirmed findings were taken; each fix has a test (unit, or the fake-docker store script test)
and the sandbox scenarios were run again.

| Finding | Fix |
| --- | --- |
| `init` threw on a `fleet.json` with comments (as in `samples/fleet.json`), after Redis was already replaced | The file is read first, with comments and trailing commas allowed; an unreadable one stops `init` before any change |
| `init` again wrote cluster id `home` and the host name over what the file said, and forced the default TLS directory and client port | Cluster id, name, TLS directory and client port come from the file unless given; a different `--cluster-id` is refused |
| `add-machine` again reset slots, ports, transient and the store to defaults and dropped other keys, though the diagnostics recommend re-running it | Unset options keep what the machine's `fleet.json` says; other keys stay (decision 21) |
| The flock copy ran its script in the remote login shell, which fails under fish | `bash -c '…'`, as every other step |
| `init` removed a working Redis before knowing a new one would start, and restarted it on every run | Left alone when nothing changed (container label); the image is pulled before the old container goes |
| The join wait could exceed `--join-wait` (an Orleans client start has no deadline), and the firewall steps came only after it | Each client start is bounded by the time left; root steps are printed before the wait |
| The new build replaced the running agent's files while .NET setup (minutes) still ran | .NET first; the build is unpacked beside the old one and swapped only while the agent is stopped |
| A missing local certificate surfaced as "did not join" after everything was done | Checked before the first remote change, with the fix named (`init --advertise`) |
| The agent from before the restart could satisfy the join check; the detached path did not wait for the old process to exit | Only a status reported after the restart (machine clock, printed by the start script) counts; the old process is waited for (30 s, then killed, only if its command line is flock's) |
| No firewall step when the state is unreadable without root (`ufw status` on Ubuntu), for the store and this machine | The "installed but unreadable" case prints both commands as conditional; the unreachable-store message mentions a firewall |
| A store hiccup ended `flock test` at once (and was detected by matching a string prefix) | Typed diagnosis: a rejected certificate ends it at once, an unreachable store is retried for the usual 60 s |
| Exceptions from listing members escaped `init` and `fleet status`; a single-file build failed after the certificate upload | Caught and reported; a build without `Flock.dll` is refused up front |
| A kept certificate was never checked against its key | The probe reports the key and, where openssl exists, whether it matches; `init` checks its own pair |

Suspicions from the same review:
- **Linger**: taken; `add-machine` warns after the join when linger is off.
- **Mixed builds**: taken; protocol 3 (decision 22).
- **`&` in paths**: taken; the unit placeholders are substituted with quoted replacements, which bash 5.2 does not
  expand.
- **IPv6 store address**: taken; it is written in brackets. Not taken: an SSH config alias as `--ssh` still becomes
  the default advertise address and SAN, which other machines cannot resolve; `--advertise` or `--san` covers it.
- **Loopback store**: taken; `add-machine` refuses to copy a loopback store address unless `--redis` is given.
- **Clock skew**: not changed, listed under open risks.
- **Classifying TLS errors by message text**: not changed; the sandbox showed the expected texts for a foreign
  certificate and a closed port. Unverified for other failures.
- **Rootless Docker** (`--user` with 0700 directories) and **`flock test --advertise` outside the certificate's
  names**: not changed and not tested; git's host check would fail on the agents with a clear error in the second
  case.

## Rehearsal from bare machines (round 5)

The owner's steps ("What's left" below) followed literally, from nothing, in the sandbox (`scenarios.sh bare`):
- "server" and "desktop": `sandbox/fleet/bare`, an `ubuntu:24.04` with sshd, git, curl and the Docker CLI. No .NET,
  no ICU, no systemd.
- "laptop": the client container with a fresh HOME and flock installed with `dotnet tool update --global`.
- All machines share the host's network, so the agents and Redis got non-default ports (`--silo-port`,
  `--gateway-port`, `--store-port 6392`, and `--redis` because the store's address is a loopback one). Nothing else
  differs from the documented commands.

| Step | Time | What happened |
| --- | --- | --- |
| 1. install | 6 s pack, under 1 s install | `flock fleet init` then ran util-linux's `/usr/bin/flock` ("flock: failed to execute init"). `dotnet tool install --global` appends `~/.dotnet/tools` to the end of PATH, and this laptop's own PATH has `/usr/bin` first too. **Fixed in the docs** (step 1, README) |
| 2. `init --advertise --store-ssh server` | 4.2 s | CA, Redis on server, the laptop's certificate and fleet.json, "store: answers" |
| 3. `add-machine desktop` | 14 s, failed | The SDK went into `~/.dotnet`, but dotnet died: no ICU on a bare Ubuntu. flock said only "the monitored command dumped core" and printed no root step. **Fixed**: the inventory reports the ICU line, and add-machine prints `sudo apt-get update && sudo apt-get install -y libicu-dev` (test: `A_dotnet_that_dies_without_ICU_is_reported_with_the_package_to_install`) |
| root step, then `add-machine desktop` again | 5.8 s | joined. Its output also told the user to set `dotnet` in hosts.json, which is SSH mode's file; add-machine writes fleet.json itself. **Fixed** (`FleetSetupNotes`) |
| `add-machine server` | 97 s | SDK download included; joined |
| `fleet status` | | both online, desktop `online*` (transient), .NET 10.0.405 |
| `samples/plan.json` of the sandbox | 27 s | 15 passed, 1 failed: the planted failure, whose retry marker lives in a volume the bare machines did not mount (the scenario mounts it now) |
| `samples/aspire-env` | 28 s | 4 passed; cold environment on server 24 s |

`scenarios.sh bare` repeats all of this (without NEXT) and passed at 22:32, from deleting the machines to the last
result, in 5 min 52 s: init 4 s; add-machine desktop without ICU stopped after 15 s and printed the root step; after
it, add-machine desktop 5 s and server 19 s; sample 27 s (16 passed, the planted failure passed on retry, as
intended); aspire-env 22 s (4 passed, 2 retried; see below); aspire-testing 229 s (6 passed, 4 retried; see
"Aspire.Hosting.Testing on the fleet").

The aspire-env retries in that run have a confirmed cause, and it is the sandbox: desktop's AppHost could not bind
its dashboard's fixed port ("Failed to bind to address http://127.0.0.1:18890: address already in use") because
server's AppHost, on the same network namespace, already had it. Its shards were retried on server and passed.

For NEXT, step 5 said its SDK "comes with `flock hosts setup --plan`", but that command only knows the machines in
hosts.json, and fleet machines are not there. **Added `flock fleet add-machine --plan <plan>`**: it reads the plan's
repository (global.json, the test projects' target frameworks) as `hosts setup --plan` does and installs that SDK and
those runtimes too. Both machines: 35 s each, SDK 11.0.101 installed next to 10.0.405. For the video tests, the server
got the root steps a user would run (`apt-get install ffmpeg` and Chromium's libraries) and Playwright's browser cache.

| NEXT run (`flock-plan-mixed.json`, 11 shards, Cloud.Tests in 6 with `requires`) | Result |
| --- | --- |
| 1 (cold: 241.7 MiB fetched per machine in 6 s, environments 44 s and 46 s) | 413 s; 5,859 passed, 3 failed. desktop joined "lacks ffmpeg, ~/.cache/ms-playwright/chromium_headless_shell-*" and got no Cloud.Tests shard. Two failures were `PollingGrainReactivationTests`: "Address already in use". NEXT's tests start Orleans with `UseLocalhostClustering()`, which binds 11111 and 30000, **flock agent's default ports**: on every real fleet machine these tests would fail. **Fixed**: the defaults are now 11311 and 30311 (test: `Without_anything_given_or_recorded_the_defaults_and_the_ssh_host_apply`); a machine whose fleet.json names a port keeps it. The third was mine: I had copied Chromium build 1259, NEXT's Playwright wants 1248, and `requires` accepted any `chromium_headless_shell-*` |
| 2 (sandbox agent-1, which held 11111 here, stopped; Chromium 1248 added) | **305 s; 5,862 passed, 0 failed, 12 skipped.** Fetch 106.7 KiB per machine; both environments reused within a second of joining (AppHost up 7 min); Cloud.Tests built in 6 and 8 s. Every Cloud.Tests shard ran on server (2 slots), desktop ran the Profiles shards and the small projects. One flaky test, NEXT's own: `MatchdayLoadTests_Direct.SmallMatchday` (a duplicate stored event under concurrency) failed once and passed on retry |

What a new user still has to know, now in "What's left": put `~/.dotnet/tools` first on PATH; ICU, ffmpeg and
Chromium's libraries are root steps; require the exact Chromium build a repository's Playwright wants.

## Fleet view in `flock ui`

`flock ui` has a Fleet page (`/fleet`, the link above the run list). Every 3 s it shows, from the fleet itself:
- each machine: state (online, stale, offline; transient marked), busy and total slots, CPUs and load, free memory,
  .NET, flock version, checked tools (missing ones as `!ffmpeg`) and warm environments;
- what each machine does now: the shards it runs in this machine's runs (with attempt and running time) and which
  run's coordinator it holds; for other clients' runs, how many slots are busy;
- the runs in the fleet, with their coordinator; this machine's runs link to their run view.

The UI holds one Orleans client, connected on first use and again after a failure (at most every 15 s), so it starts
without a fleet and picks one up later. Without a fleet.json it says the machine is not in a fleet. The machine list is
what `flock fleet status` reads (`IFleetGrain.GetMachines`); the shards and the coordinator come from this machine's
own `events.jsonl`, so no grain changed and the fleet protocol stays 3. Code: `src/Flock/Ui/FleetView.cs`,
`/api/fleet` in `UiServer.cs`; tests: `Fleet_endpoint_*` and `Running_shards_*` in `UiServerTests`.

Checked live during NEXT run 1 (above): server showed "coordinator · NEXTtrial 7cc2b0" and its two Cloud.Tests shards
with running times; desktop, idle, showed its two warm environments.

Not built: shards of other clients' runs (that would need the run grain to list its leases: a grain change). Since
the UI round the page has machine cards with sparklines, Drain/Undrain (loopback only) and the doctor inline
([ui.md](ui.md)); `MachineStatus.Draining` carries the drain flag.

## Aspire.Hosting.Testing on the fleet

`samples/aspire-testing` is the other way to give integration tests their resources. Its tests start the AppHost
themselves with `DistributedApplicationTestingBuilder` (Aspire 13.4.6): each test class's fixture gets its own Postgres
with its own database on a random port, removed when the class ends. The plan (3 shards, one per class) only adds
`"requires": ["docker"]`; there is no `environment`. flock needs nothing special for it: a shard is `dotnet test` with
a filter, and whatever the tests start, they start on the machine that runs the shard. CI builds the sample.

Runs on the bare fleet (desktop and server, 2 slots each, Docker of the host):

| Run | Result |
| --- | --- |
| 1 (first build on both machines) | 53 s; 6 passed. Both desktop shards failed after 37 s ("resource 'shop' failed to start"), and their retries passed on server (4 tests marked flaky) |
| 2 (`--host desktop`, two shards at once on one machine, then the third) | 26 s; 6 passed, no retry. Shards 11 to 14 s, of which about 8 s are Postgres starting |
| 3 and 4 (both machines again) | 202 s and 229 s; 6 passed each, 4 flaky each: desktop's shards waited out the fixture's 3 minutes for Postgres, then passed on server |
| 5 (desktop's stale aspire-env AppHost killed first) | 231 s; 6 passed, 2 flaky: this time a server shard waited 3 minutes and passed on desktop |

Every test passed in every run, but runs 1 and 3 to 5 needed retries. Round 6 found the cause; it is the sandbox's,
not flock's or the fleet's:
- **Reproduced without flock.** Two containers on the host network and the host's Docker socket, each with its own
  HOME, ran `dotnet test` on this sample at the same time. One passed in 4 s; the other failed 2 of 6 tests after
  2 min 51 s, the same error as on the fleet.
- **DCP's own logs** (`DCP_DIAGNOSTICS_LOG_LEVEL=debug`, `DCP_DIAGNOSTICS_LOG_FOLDER`) show it:
  - DCP labels each session network with its creator's PID and start time
    (`docker network create --label com.microsoft.developer.usvc-dev.creatorProcessId=466 … aspire-session-network-pxchrxcr-AspireTesting`).
  - On start, every DCP runs a "resource harvester" that removes non-persistent networks whose creator process it
    cannot find. Container a's DCP logged `"Removed networks":["d893eaee…"]`, which was container b's session network.
  - b's Postgres container then failed: `failed to set up container networking: network d893eaee… not found`, and
    the fixture waited out its 3 minutes.
- **Why only here.** The two simulated machines had separate PID namespaces but one Docker daemon, so each DCP saw
  the other's networks but not its processes. The flock agents (`agent-1` to `agent-3`) already run with
  `--pid host` for the same kind of PID check by flock (see "Warm environment"); the bare machines did not.
- **Fixed in the sandbox.** The bare machines now run with `--pid host`. The same two-container test with
  `--pid host`: both passed, twice in a row, with no network removed. `scenarios.sh bare` afterwards (2 min 14 s from deleting
  the machines to the last result), both machines at once: aspire-testing 6 passed in **18 s with no retry** (202 to 231 s with retries before), aspire-env 4 passed in
  20 s with no retry, the sample 16 passed in 29 s.

Real machines each have their own Docker daemon, so this cannot happen between them. It can happen anywhere several
PID namespaces share one Docker daemon: agents in containers that mount the host's Docker socket (the Kubernetes
note below), or Aspire tests in a dev container next to tests on the host. Run such agents in the host's PID
namespace.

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
only for CPU, or limit class parallelism in the test project (`xunit.runner.json`, `maxParallelThreads`). Images are
pulled per machine, once; give the first run time for that (the fixture here waits up to 3 minutes).

## Review of round 5 (Fable, on `1143959..5a18c76`, then the whole branch)

| Finding | Fix |
| --- | --- |
| A cancel the run grain did not take (coordinator moving) was never sent again: Ctrl+C ignored, and the "no agent" give-up could loop forever | `PendingCancel` sends it on every turn until taken and fails the run after 2 minutes (`PendingCancelTests`) |
| `add-machine --plan` for a .NET 8 repository could leave `~/.dotnet` without runtime 10, and the agent runs from there | The plan's requirements always include flock's runtime (`A_plan_install_always_carries_the_runtime_flock_runs_on`) |
| After a coordinator outage of 3 to 5 minutes, agents left the run for good while the client still waited; a `Prepared` that could not be reported left the machine "preparing" | An agent that left for an unreachable coordinator looks at the run again after 10 s and rejoins; an unreported `Prepared` leaves the run the same way (`A_run_left_for_an_unreachable_coordinator_is_joined_again_and_a_finished_one_never`; the rejoin itself is unit-tested only (round 6 below). Live, Redis stopped for 210 s mid-run (sandbox, plan-12): the run passed, 32 tests in 323 s; the agents killed their three attempts after 180 s and the coordinator requeued them 60 s after Redis was back. The slots were busy during the outage, so no agent reached the leave-and-rejoin path) |
| `flock ui` leaked an Orleans client (and its Redis connection) when a fleet request was aborted while connecting; the TLS material of each attempt was never disposed | The client host and TLS are disposed on every failed or cancelled connect, and the UI connects with its own lifetime, not the request's (no test: reading only) |
| Browser Back from `/fleet` to `/` kept the fleet view | `/` sets the run view again |
| (note) A fleet.json without ports moves to the new default ports on upgrade | `fleet init` now writes both ports into a new fleet.json (`A_fleet_json_init_creates_names_its_ports`); `add-machine` always did |

## Round 6: coordinator killed mid-run, and when agents leave a run

The coordinator's silo was killed mid-run in the sandbox (`scenarios.sh kill-coordinator`, and by hand with a
2-shard plan so that idle slots keep asking for work):

| Run | Orphan timeout | Result |
| --- | --- | --- |
| plan-12, coordinator agent-3 killed at 5.8 s | 3 min (default) | Run grain back on agent-1 at 12.3 s from its saved state; agent-3's attempt requeued; **passed in 54.1 s, 32 tests** |
| plan-12, coordinator agent-1 killed at 6.8 s | 4 s (`FLOCK_AGENT_ORPHAN_SECONDS=4`) | Back on agent-2 at 11.5 s; the survivors' two running attempts were killed at 4 s and requeued; passed in 90.4 s, 32 tests |
| plan-12, coordinator killed with 9 of 12 shards done | 4 s | passed in 54 s, 32 tests |
| plan-2 (idle slots), coordinator killed after both shards started | 4 s | passed in 29 s, and again in 48 s after the fix below, 7 tests each |
| plan-2, Redis stopped for 40 s instead | 4 s | passed in 124 s, 7 tests |

**Agents rejoin, but here they never had to leave.** In no run did an agent leave the run. A dead coordinator silo is
declared dead and the run grain reactivated within about 10 s, and the agents' calls simply reached the new
activation. While Redis was down, idle slots kept getting answers: `Take` with nothing to give writes nothing. So the
leave-and-rejoin path (round 5's fix) needs a coordinator that stays a member but cannot be reached for minutes, such
as a network partition between one agent and the coordinator's silo. The sandbox's machines share one network, so I
could not make one; that path is still tested only by unit tests.

Fixed on the way (tests: `The_orphan_timeout_counts_from_the_start_of_the_first_failed_call`,
`The_orphan_timeout_can_be_lowered_for_tests_only_by_a_positive_number`):
- The outage clock started when the first failed call *returned*. A call to a dead silo fails only after Orleans'
  10 s response timeout, so 10 s of every outage went uncounted. It now starts when that call was made.
- `FLOCK_AGENT_ORPHAN_SECONDS` lowers the orphan timeout (3 min) for tests; `fleet.sh` passes it to the agents.

Also fixed: a second `flock test --fleet` on a machine whose client port (7480) was taken crashed with a stack trace
("Failed to bind to address https://[::]:7480: address already in use"). It now says the port is in use and names
`--client-port` (test: `A_client_port_already_taken_is_recognized_for_a_plain_message`).

**NEXT with the laptop as a native agent.** `flock agent` ran natively on this laptop: 2 slots, all 24 CPUs, .NET
11.0.101, ffmpeg and Playwright's Chromium, its flock home in `~/.cache/flock-laptop-agent` (outside every
repository), and a certificate from the sandbox CA. It ran next to sandbox agent-1 (4 CPUs, 11 GB, 2 slots), with
the plan `flock-plan-mixed.json` (11 shards, Cloud.Tests in 6). Load average was 13.7 at the start (Nexty's test hunts).

| | |
| --- | --- |
| Result | **5,862 passed, 0 failed, 12 skipped, 350 s**; 3 flaky |
| Transfer | laptop 241.7 MiB in 3.1 s (first time), agent-1 106.7 KiB |
| Environments | Postgres and Neo4j per machine, cold: laptop 26 s, agent-1 29 s |
| Coordinator | agent-1 |
| Shards | laptop: the small projects, both Profiles shards (24 and 26 s) and Cloud.Tests shards 3 and 4 (build 54 s, attempts 153 s and 125 s). agent-1: Cloud.Tests 1, 2, 5 and 6 (136 to 164 s) and both retries |
| Flaky | Shards 3 and 4 failed 3 tests on the laptop (`BidiLinkSynchronizationApiTests.InitiateUpload_WithLinks_ShouldCreateBidirectionalLinks` and both cases of `ContentExportAppendRenderingTests.Appending_custom_footage_preserves_every_previously_rendered_frame`); the retries on agent-1 passed. I did not find out why they failed on the laptop; the machine was loaded at the time |

The result table names only the last attempt's machine, so the laptop's two Cloud.Tests attempts appear under
agent-1; `events.jsonl` and `flock ui` show both.

Also seen, not changed: with a 4 s orphan timeout, an attempt that passed during the Redis outage could not report
its result, and the coordinator requeued it 60 s after Redis was back (the renewal timeout). With the default
3 minutes this needs an outage over 3 minutes.

## Security

What protects what, and what does not.

- **Nobody without a fleet certificate gets anywhere.** The TLS probe scenario connected with no certificate, with
  one from another CA, and with a fleet certificate to Redis, a silo port and a gateway port (the laptop listens on
  none). Only the fleet certificate was accepted:
  - Redis answers `tlsv13 alert certificate required`;
  - the Orleans endpoints close the connection right after the handshake.
  - A rogue agent with a foreign CA cannot even reach Redis, so it never shows up in the membership table.
- **What a fleet certificate allows: everything.** Any holder can start a run, and a run executes arbitrary code
  (builds and tests) on every agent, with the agent user's rights and its Docker socket (on a usual Docker setup,
  root on that machine). It can read and write any machine's content store (`ContentGrain`): the snapshots and
  results there, never a path outside it (blobs are named by a hex id that is checked against the content). Orleans
  has no per-call identity, so roles in certificates would not be enforced. Mitigations:
  - keep `ca.key` on one machine (the laptop), never on agents;
  - keys are 0600 PEM files;
  - certificates last 2 years;
  - rotation is `fleet init` anew plus re-issuing every certificate (no revocation list).
- **Redis** sees the run state, including plan contents, failure messages and stack traces, in plain form; it is
  protected by mutual TLS only. Run it bound to the LAN address, not 0.0.0.0, if the machine has other networks.
- **`flock ui --lan`** remains plain HTTP and unauthenticated, as before. It reads local files and, on the Fleet page,
  what the fleet reports about its machines (names, resources, versions, runs), which anyone on the LAN can then see.
  It has no actions: start, stop, drain and doctor are refused with `--lan` (docs/ui.md).
- **The warm Aspire dashboard** binds to the LAN address unauthenticated, as in SSH mode (docs/warm-env.md).

## Open risks

- **Version skew.**
  - Agents and clients of different fleet protocols simply don't see each other: a separate cluster per protocol.
    A client of this build names the agents of other protocols (see diagnostics); an older client does not.
  - Within one protocol, mixed flock builds share grains. A run grain then runs the code of whichever agent hosts
    it, so a behaviour change without a protocol bump can surprise. Bump `FleetProtocol.Version` on any change to
    the grains or the queue rules.
  - Orleans itself must match: 10.4.x on all machines, which one flock build guarantees.
  - .NET SDKs per machine are as in SSH mode (`flock hosts setup`).
- **Ports.** Agent: silo 11311 and gateway 30311 (not Orleans' own 11111 and 30000, which tests that call `UseLocalhostClustering()` bind; see round 5). Redis: 6390. Client: none (since round 10 code and results go over the client's own connections to the cluster).
  - Every machine must reach every agent's silo port (peers copy code from each other there), the client must reach
    some gateway; everyone must reach Redis.
  - Firewalls need those ports open on the LAN. On Linux with firewalld or ufw, opening a port needs root once
    (`sudo firewall-cmd --add-port=11311/tcp --add-port=30311/tcp --permanent`, or `sudo ufw allow 11311,30311/tcp`).
  - The desktop agent itself needs no root: no port below 1024, and the agent runs as the user in the `docker`
    group.
- **The client needs no inbound port and no SSH for a run** (SSH stays for `add-machine`, `update` and `doctor`). It
  must reach the agents' gateways and Redis, so a laptop on another network (travel) needs a VPN into the LAN.
- **Redis is a single point of failure.** Without it no run can start, and death detection stops. It needs a machine
  that is always on; the laptop is not one.
- **Sleeping machines.** A suspended laptop is a paused silo:
  - its attempts move after 6 to 11 s, and on wake-up it rejoins as a new silo;
  - its in-flight test processes are killed on wake-up, but processes started outside flock's job control would
    not be.
  - If the client laptop sleeps, the run grain cancels the run after 120 s.
- **The `[UnsafeAccessor]` into Orleans' internal `EnvironmentStatistics` constructor** can break on an Orleans
  upgrade. The failure is loud: a `MissingMethodException` at the first placement.
- **The coordinator on a transient machine.** Solved for machines marked transient (above). An unmarked machine
  that disappears still costs one coordinator failover (seen: 5 to 9 s).
- **Orleans 10 reactivated the run grain on a surviving silo when another silo died**, even when the grain's own
  silo was fine (kill and churn scenarios). Nothing was lost and the client re-polled. I assume this comes from
  grain-directory partitions moving, but did not confirm the cause in Orleans' source.
- **Clock skew.** The diagnostics call a member live when its I-am-alive time is within two minutes of the reader's
  clock, so machines more than two minutes apart would show live agents as gone. NTP keeps home machines far closer.
- **Measured with sleep-based sample tests.** CPU load does not slow them down, so the placement scenario shows the
  routing decision, not a speed-up; with real CPU-bound tests the trade-off should favour it, but that is untested.

## What's left before the real laptop and desktop

Everything runs on the laptop: it keeps the CA and runs `flock test`. The laptop has no fleet yet (no
`~/.config/flock/fleet.json`, no agent unit), so step 3 creates one. `stefan@<server>` is the always-on machine; it
gets Redis and runs an agent. SSH keys from the laptop to it and to the desktop must work without a prompt.

```sh
# 1. Install flock from this branch, then open a new shell (it puts ~/.dotnet/tools before /usr/bin/flock).
./install.sh

# 2. Save the .flock.json below as ~/NEXT/.flock.json (once; committing it is your call).

# 3. The always-on machine: creates the fleet (CA, this laptop's certificate, Redis there), then makes it an agent
#    with what NEXT needs (.NET 11).
flock fleet add-machine server --ssh stefan@<server> --slots 2 --store --repo ~/NEXT

# 4. The desktop, some evening while it is on:
flock fleet add-machine desktop --ssh stefan@192.168.178.71 --slots 2 --transient --repo ~/NEXT

# 5. Paste the one `ssh -t ... 'sudo ...'` line each add-machine printed (root there: ICU on a bare Ubuntu, linger,
#    the agent ports 11311/30311 and 6390 on the server, docker group). If add-machine stopped at ICU, run it again.

# 6. Check, then run (in ~/NEXT):
cd ~/NEXT
flock fleet doctor        # every machine; prints the exact command for anything missing (ffmpeg, for example)
flock test
```

`~/NEXT/.flock.json`:

```json
{
  "repoName": "NEXT",
  "runsettings": "src/tests.runsettings",
  "filter": "Category!=FlakyIntegrationTest",
  "environment": { "appHost": "src/tests/Leagues.Tests.AppHost/Leagues.Tests.AppHost.csproj" },
  "projects": {
    "Cloud.Tests": { "requires": ["ffmpeg", "~/.cache/ms-playwright/chromium_headless_shell-1248"] }
  }
}
```

Notes:
- A desktop that sleeps can be woken for runs: `flock fleet wake desktop`, or `"wakeOnRun": true` in the laptop's
  fleet.json (off by default). It needs Wake-on-LAN on in the desktop's firmware and NIC (`sudo ethtool -s <nic> wol g`,
  once), and add-machine run once more for the desktop to record its MAC address.
- The laptop opens no port and needs no SSH for a run: code and results travel over its own connection to the fleet,
  and the desktop copies most of a run's code from the server rather than over the laptop's link.
- A machine without ffmpeg (root; `flock fleet doctor` prints the command) gets no Cloud.Tests shard. The agents
  install Chromium's headless shell themselves, at the build NEXT's Playwright wants. Chromium's system libraries need
  root once per machine, after its first run built Cloud.Tests there:
  `ssh -t stefan@<server> 'cd ~/.flock/NEXT/wt-0/src/tests/Cloud.Tests/bin/Release/net11.0/.playwright && sudo ./node/linux-x64/node package/cli.js install-deps chromium'`.
  Cloud.Tests needs 8 to 12 GB per shard.
- The first `flock test` line says "mode: fleet (desktop, server online)". With the desktop off, it runs on the server
  alone. Without any agent, it falls back to `~/.config/flock/hosts.json` over SSH.
- Watch one evening: the desktop joins mid-run when it boots and leaves when it shuts down, and never holds the run's
  coordinator. If it was off while flock was updated, the first `flock test` after it boots updates it.
- After a change to flock: `./install.sh`, then `flock test` (it updates the agents first). When something is off:
  `flock fleet doctor`.

Rehearsal: `scenarios.sh firstrun` runs steps 3 to 6 from bare Ubuntu machines (round 8: 171 to 235 s, both
samples passing), and `install.sh` was run twice with a fresh HOME (the first run fixed PATH, the second found the
tool first). What the sandbox cannot show: real separate machines (it shares one network and one
Docker daemon), systemd user units and linger (no systemd in the containers), firewalls, and the desktop booting and
shutting down during a run.

Open points, none blocking:
- An update restarts an agent; one busy with a run is skipped until it is idle, so after `./install.sh` a machine
  stays on its old build while it is in another client's run (its own protocol still decides whether it can take part).
- In a repository without earlier flock runs, the first `flock test` runs each project as one shard (no timings yet).
- Machines without systemd run the agent detached; it does not survive a reboot there.
- Agents install Playwright's browsers only; SDKs come from `add-machine --repo`, system packages from root.
- Docker images from peers (round 12) were measured with NEXT's images but not in a NEXT run: with a Docker daemon per
  agent the sandbox cannot run an Aspire AppHost, whose containers listen on the daemon's own loopback. On real machines
  daemon and agent share it. When an image version changes, machines that start the same run still each pull it once.
- A machine offers only the packages it knows a repository uses: what its builds' assets and deps.json files name and
  what appeared during its builds. Packages it had installed before it recorded anything and that no file names (the
  Aspire packs of a warm environment it has not rebuilt since: 260 MiB for NEXT in one run) come from nuget.org for the
  next new machine, until a machine that downloaded them offers them (in the final run 794.7 KiB were left).
- With a fast internet line a peer copy saves bytes more than time (the sandbox's line reached nuget.org at about
  60 MB/s; Playwright's CDN beat a peer copy that ran during builds).
- Files a test writes into a worktree outside the manifest's paths stay there across runs (`git clean -fd` removed
  them before round 10).
- Leaving and rejoining a run after a coordinator outage longer than 3 minutes is unit-tested, not live-tested
  (round 6: the sandbox cannot partition one machine from another).
- On the laptop, three of NEXT's video and media tests failed once and passed on retry on another machine (round 6);
  not investigated.
- The Fleet page is read-only: no drain buttons, and it shows shards only for this machine's own runs.
- An existing fleet.json without `siloPort`/`gatewayPort` (written by hand, or by `fleet init` before round 5) moves to
  11311/30311 when its agent is updated; open those ports, or write the old ones into the file.

## Round 7: flock test with nothing else

Measured from bare machines, the same sandbox as round 5 (two Ubuntu machines without .NET or ICU, a fresh laptop
HOME).

| | Before (round 6 docs) | After (round 7) |
| --- | --- | --- |
| Install | pack with a timestamped version, `dotnet tool update` with 4 flags, fix PATH by hand, check `command -v flock` | `./install.sh` |
| Fleet | `init --advertise <laptop IP> --store-ssh …`, then per machine `add-machine` with up to 6 flags including `--san` and `--plan <plan file>` | `init --store-ssh …`, then per machine `add-machine … --repo <checkout>` |
| Root | SSH to each machine and type the printed commands | paste one `ssh -t` line per machine |
| Plan | run NEXT's `test-projects.py --plan-only --environment … --shard-project Cloud.Tests=N`, add `requires` by hand, again whenever tests change | one `.flock.json` in the repository, once |
| First run | `flock test --plan <plan> --fleet` | `flock test` |
| Count, 2 machines | 3 to install, 1 init, 2 for the plan, 2 add-machine, about 9 root commands typed on 3 machines, 1 run: about 19, a plan file, the laptop's IP | 1 install, 1 init, 2 add-machine, 3 pasted `ssh -t`/firewall lines, 1 run: 8, and one `.flock.json` |
| Daily run | regenerate the plan, then `flock test --plan … --fleet` | `flock test` |
| After a flock change | pack and install (3 commands), then `add-machine` again per machine | `./install.sh`, `flock test` |

`scenarios.sh firstrun` (round 7's steps, from deleting the machines): init 5 s (address found: "advertise: 127.0.0.1
(this machine's address toward 127.0.0.1)"); add-machine desktop without ICU stopped after 18 s and printed `ssh -t
ssh://dev@127.0.0.1:2224 'sudo apt-get update && sudo apt-get install -y libicu-dev'`; after it, add-machine desktop 9 s
and server 27 s; then `flock test` in the sample, "mode: fleet (desktop, server online)", 16 passed in 36 s. In total
148 s. The runs caught three of my own mistakes:
- The samples had no `.flock.json`, so aspire-env ran without its warm environment and failed. They have one now.
- A root "step" that is only advice (`# e.g. sudo loginctl enable-linger dev`) went into the `ssh -t` line, where it
  would have commented out the steps after it. Advice lines are left out now.
- aspire-env then failed in three firstruns (183 s, 179 s), with "duplicate key value violates unique constraint
  pg_database_datname_index". I first put that down to the sandbox: one AppHost per machine fails to start there,
  because both share one host network. That part is real, and a shard on the machine without an environment fails
  and is retried elsewhere. But the retry also failed. The sample's fixture made one database per shard, and flock's
  own plan puts both test classes in one shard, so their fixtures raced on `CREATE DATABASE`. The sample now makes one
  per fixture, and docs/warm-env.md says why. After that, aspire-env passed twice on the same machines (14 s and 7 s).
  The last firstrun, on the final head: init 5 s, add-machine desktop stopped at ICU after 16 s, then desktop 7 s and
  server 21 s, the sample 28 s (16 passed) and aspire-env 22 s (4 passed, 2 of them on retry because one machine's
  environment does not start in the shared sandbox): 124 s in all.
  A repository whose class fixtures assume one class per shard has the same problem: NEXT's fixtures are per process,
  and both NEXT runs passed.

`scenarios.sh update` (after `bare`): a new build on the laptop, then `flock test` with no flags:
"updating desktop, server to this flock build (0.1.0-dev.20261220114408, d0c66287ac3d)", both updated in 6 s in
parallel, 16 passed in 32 s. The next `flock test` updated nothing (29 s). `flock fleet update` then answered "online on
this build already" for both in 2 s. The first version of it restarted both agents, 6 s each, and would have cost any
running shards. Fixed before the commit.

`scenarios.sh auto` (sandbox agents, the sample in a fresh repository with `"shardSeconds": 10`):
- run 1, "mode: fleet (agent-1, agent-2 online)": one shard (no timings yet), 16 passed, 45 s;
- run 2: 4 shards by class, 32 s;
- run 3, with every agent stopped: "fleet: no agent online; the last one seen was agent-2 at 10:33; running on this
  machine only", 6 shards on the client, 31 s.

Locally, with no fleet.json and no hosts.json, a class added after the timings were taken
(`AddedLaterTests`) ran in the remainder shard: 17 tests over 6 shards. A failed run's `rerun.json` ran exactly the 1
failed test.

**NEXT with flock's own plan.** The sandbox's NEXT clone (`next-plan-only` at `1e78a2921`, with round 1's
uncommitted AppHost change) got a `.flock.json`: repoName `NEXTtrial`, NEXT's runsettings and base filter, the test
AppHost, and Cloud.Tests' required ffmpeg and Chromium build. `flock test` ran with no flags on agent-1 alone (4 CPUs,
12 GB, 2 slots, .NET 11, moved off port 11111). The laptop's load was about 50 from other sessions (a compiler server
and ReSharper tools), so the times are not comparable with earlier rounds; the counts are the point.

| Run | Plan | Result |
| --- | --- | --- |
| 1 | `flock plan` found NEXT's 5 test projects (the same 5 as `test-projects.py`, 9.7 s the first time, then cached). Cloud.Tests was split into 4 by `"shards": 4` and the class timings of earlier runs; the remainder shard's filter was 54 KB | **5,862 passed, 0 failed, 12 skipped, 779 s.** Cloud.Tests shards: 1,277 + 1,124 + 1,165 + 1,511 tests (the remainder), 241 to 393 s each. The run recorded per-shard samples: 49 s start-up, 0.276 s of wall time per class second |
| 2 | No shard count given. From run 1's timings: Cloud.Tests in 6 (`flock plan` before the formula fix said 10, see decision 25) | **5,862 passed, 0 failed, 12 skipped, 898 s.** Cloud.Tests shards 191, 218, 229, 242, 245 and 440 s, 747 to 957 tests each. Slower than run 1 on this one 2-slot agent, because each extra shard pays start-up again; the split pays off with more slots. Progress lines appeared during the long shards |

## Round 8: no inbound port, doctor, tools, timings per path, fewer steps

All in the sandbox's bare machines (two Ubuntu machines set up from nothing by `scenarios.sh firstrun`) unless said
otherwise.

| Scenario | Result |
| --- | --- |
| `push`: `flock test --push --advertise 192.0.2.1` (nothing can reach that address) | The client process listened on **0** TCP ports during the run. `git push` over SSH 0.4 s per machine. Sample 16 passed in 26 s (pull: 24 to 32 s); aspire-env 4 passed in 6 s. The first try showed 0 tests: the final summary still read the agent-side TRX path from the coordinator's records. Fixed, with a test |
| `firstrun` with push as the default | `fleet.json` says `"transfer": "push"`; no port-7480 step printed; 121 s from bare machines, both samples passed |
| `firstrun` with `add-machine server --store` (no `fleet init`) | The first add-machine set the fleet up ("no fleet on this machine yet: setting it up with the store on server"), started Redis, then stopped at ICU with the `ssh -t` line. After the root step: server 10 s, desktop 30 s; sample 16 passed, aspire-env 4 passed; **171 s** in all (the laptop was shared) |
| `doctor` | All up: "all good", 2 machines in 4 s. Desktop's agent stopped and a tool `no-such-tool-xyz` required: 5 problems: agent not online (fix: `flock fleet update desktop`), the tool on both machines (fix: `sudo apt-get update && sudo apt-get install -y no-such-tool-xyz`), desktop's two ports (agent not running). After the printed fix: "all good" |
| `tools`: every shard requires `~/.cache/ms-playwright/chromium_headless_shell-*`, which neither machine had | Both joined ("lacks …"), built, and 18 s later: "installed without root: ~/.cache/ms-playwright/chromium_headless_shell-*" (build 1194, what Playwright 1.56 wants). 16 passed in 48 s. The first try ended after 19 s: the client counted machines that were still building as unable to take the shards. Fixed, with a test |
| All of the round's scenarios again on the final head (`10f5093`) | firstrun 235 s (the laptop was shared; both samples passed); push 0 listening sockets, `git push` 0.7 s per machine, 16 and 4 passed; doctor "all good", 5 problems, "all good"; tools: both machines installed the browser, 16 passed in 68 s |
| `samename`: `a/Tests.csproj` (6 classes) and `b/Tests.csproj` (1 class), `"shardSeconds": 15`, `--local` twice | Run 2: `a/` in 2 shards by its own timings, `b/` whole; `timings.json` keys `a/Tests.csproj` and `b/Tests.csproj`. 18 passed both times |

The owner's steps, counted for two machines:

| | Round 7 | Round 8 |
| --- | --- | --- |
| Commands | install, `fleet init`, 2 x add-machine, 2 machine root lines, the laptop's firewall line, `flock test`: 8 | install, 2 x add-machine (the first with `--store`), 2 machine root lines, `flock test`: 6 |
| Root steps on the laptop | open 7480 to 7483 | none |
| Chromium for Cloud.Tests | by hand, at the exact build | the agents install it; only its shared libraries need root |

## Review of round 11 (Fable, on `a2d05bf..` with the working tree, code only)

The diff covered rounds 10 and 11 (round 10's transfer code had no review). 12 findings, all fixed in `36193a4` or
`1711f69`; tests where there is logic:

1. Installing a shared folder deleted an existing target, so it could pull a package out from under a restore or a
   browser out from under a running test. Now an existing target is never touched, and tool installs share the gate.
   Tested (a half-restored package folder stays; an installed browser is not replaced).
2. Orleans traffic counted header bytes twice and added the process's lifetime header total on every snapshot. Now
   only the message-size histograms (header plus body) count. Tested with an upper bound.
3. A peer copy gave up when a call finished no blob, even though the blob was progressing across budgets. It now goes
   on while bytes move. Tested (a 5 MiB blob with a budget of one tick, twice at once).
4. A collection could take freshly linked package blobs before their manifest was written. Blob use is tracked in
   memory, collections and installs share one gate, and an offer is made only while all its blobs are there. Tested.
5. A machine that got packages from a peer kept them twice (store and packages folder). Installs now hard-link. Tested
   (link count).
6. Asking for a blob touched the file's timestamp, and a blob can be a hard link to a package's DLL, which MSBuild
   would then see as changed. Nothing touches files now (decision 42). Tested.
7. A folder with a symlink was copied without it, yet looked complete. Such a folder is not offered. Tested.
8. Two copies of one blob from one peer at once shared a temporary file and failed each other. One copy per blob at a
   time per machine; the other waits. Tested together with 3.
9. A blob restarted halfway through sending failed for good ("rejected twice"). The rest of it is read but not sent,
   then it goes again from 0. Tested with a fake store that restarts once; the test fails without the fix.
10. A machine that joined again while its first transfer was still retrying got a second transfer, and the stale one
    could mark it gone. One transfer per machine at a time; traffic counts from each join.
11. The end of a run waited for transfers stuck in a long copy call. It waits at most 5 s.
12. Minor: the writer-lock map never shrank (pruned); `CopyResult.Bytes` documented as wire bytes; a one-part path in
    a peer's manifest threw (ignored now); `flock fleet wake` threw on a hand-edited broadcast address (skipped); a
    compressed chunk could inflate without limit (4 MiB cap, tested).

Checked without findings: path validation of everything a peer or the client sends, worktree symlink handling, the
termination of the transfer rounds, a peer dying mid-copy, TRX verification, the Wake-on-LAN packet and broadcast math.

## Review of round 8 (Fable, on `bdc439e..c9f022f`, code only)

Ten findings, all fixed in `10f5093`, with tests where there is logic:
1. Ctrl+C, or a failure, while a TRX was being copied escaped the run loop. The coordinator then got no cancel, and
   the run printed no summary.
2. `add-machine --store` on a machine that had a fleet.json but not the CA would have started a second fleet there,
   with a new CA, and locked the machine out of its own. Now only a machine without a fleet.json gets one.
3. Doctor timed the clock over all its checks, not over the one call that reads the clock, so a 15 s skew could
   pass.
4. A failed push was never retried, and machines it could not push to sat in the run for 5 minutes. A push run now
   lets in only the machines in machines.json, fails at once when that file is empty, and retries a push three times.
5. The agent's 5-minute wait for a push counted from the start, so a slow first push of a big repository would be
   cut off. It now counts from the last sign of objects arriving.
6. The client copied any path an agent named, which mattered most for the laptop's own agent (a local copy). Now only
   a `.trx` of this run under that agent's flock home is copied.
7. Doctor said "ok" when it could not read a machine's fleet.json or run the tools check. Both are now problems, and
   add-machine says so too.
8. Only the first Playwright CLI in the build output installed browsers. Test projects on different Playwright
   versions each get theirs now.
9. An installer that hung or crashed, or a lost `ToolsChanged` call, left no reason in the run. Both are reported
   now, and a lost call makes the agent leave and join again.
10. An old timings entry under a name shared by two projects went to whichever project ran first. It is now dropped.

## Review of round 7 (Fable, on `023dc14..53369af`, code only, then on `023dc14..09dd628`)

First pass, twelve findings; 11 fixed with tests in `f14ddf8`, 1 left:
1. Test projects under non-ASCII paths were dropped (`git ls-tree` quotes them). Fixed: `-z`.
2. The project cache stored answers that a restore can change. An unrestored project whose test SDK comes from a
   props file evaluates to an empty `IsTestProject`. Fixed: an empty answer counts as "no" only when the project's
   `project.assets.json` exists, and answers read from a file are never cached.
3. `rerun.json` narrowed a shard to its failed tests even after the testhost crashed, which drops the tests that never
   ran. Fixed: the same rule as a partial retry.
4. Updating restarted agents busy with another client's run. Fixed: busy agents are skipped and named.
5. An exception during an update could fail the run. Fixed: caught per machine.
6. A registered repository that is gone blocked updates for good. Fixed: the update goes on without it.
7. A rerun shrank class timings to the rerun tests' share. Fixed: merges never shrink a class.
8. A shard that passed without a TRX (all its classes deleted) kept the class list from ever being replaced. Fixed.
9. A partial run replaced the wall-time samples with a subset. Fixed: only complete runs replace them.
10. Not fixed (nit): two test projects with the same file name share one timings entry. The plan is still correct,
    thanks to the remainder shard, only less balanced.
11. Class grouping compared with case, VSTest's `~` without. Fixed.
12. Agents without a reported build were never auto-updated, and concurrent writers shared one tmp file name. Fixed.

Second pass, on everything up to `09dd628` with weight on what came after the first: ten findings, all fixed in
`802cd56`, with tests where there is logic:
1. A timed-out shard stayed in the progress line's running list.
2. TRX seeding from a narrowly filtered run gave an absurd rate (40 s wall for 0.5 s of tests). Now only runs that
   covered at least half of a project's known class time count.
3. A fallback client port may not be open in an older setup's firewall. The line now says to open it.
4. One project that could only be read from its file switched the project cache off for every run. Now only that
   project is asked again.
5. An exception in the progress loop could skip the run's final bookkeeping.
6. Unreadable or vanishing run directories could crash planning, and a project whose assembly name differs from its
   csproj walked every run ever kept. Now guarded, and only the newest 10 runs are read.
7. `flock plan` and `flock hosts setup` created `.flock/` without its self-ignore.
8. A client server whose port was taken was not disposed.
9. Before the first shard, the progress line read like a stall. It now says "preparing".
10. A doc comment was attached to the wrong class.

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
