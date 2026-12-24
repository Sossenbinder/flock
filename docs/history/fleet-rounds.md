# How fleet mode was built: rounds, measurements and reviews

The record of rounds 1 to 13 on the branch `fleet-orleans`: what each round changed, what was measured in the sandbox
and with NEXT (the owner's own repository, a large real one), and what the reviews found. Nothing here is needed to use
flock ([fleet.md](../fleet.md)) or to understand it ([fleet-design.md](../fleet-design.md)); figures and wording are from the day
they were written, and later rounds changed some of what earlier ones describe. "Decision N" is a decision in fleet-design.md.
The plan before round 1 and its review: [fleet-plan.md](fleet-plan.md); the very first outline (SSH mode): [outline.md](outline.md).

## The rounds, latest first

Round 13: **polish for the first real setup.** Two machines and a laptop as containers with their own systemd, address, sshd,
Docker daemon and firewall (`sandbox/machines/`) took the documented setup literally. From nothing to two healthy agents: two
`add-machine` commands, one pasted root line each, the commands again; about 90 s of flock's own time.
- *Found on those machines and fixed:* a bare machine needed three attempts, each naming only the next root step (now all at once);
  the agent did not get the Docker group until its user manager restarted; `add-machine` waited 90 s for an agent that could not
  join yet; image sharing offered nothing on Ubuntu's own Docker 29.1, which does not say whether an image was pulled; two
  updates in parallel raced on `.flock/test-projects.json`; an agent whose `~/.flock/store` was deleted while it ran never
  received code again; a new certificate authority left the laptop's own agent on the old certificate; the browser that agents
  install could not start for want of `libnss3.so`; setup left a core file in the home directory (.NET without ICU);
  an agent that cannot reach the store took two minutes to stop, at every shutdown of a laptop away from home (now 2 s).
- *NEXT on those machines*, set up from nothing: 5,861 passed and 1 failed in 727 s (the browser), then, with the libraries, and the
  desktop emptied as a new machine, **5,862 passed, 0 failed in 589 s** (4 tests on the second try). The
  desktop got everything from the server: 321.7 MiB of code, 4,576.7 MiB of packages in 37 s (0 B from nuget.org), 5 Docker images
  (772.7 MiB) in 41 s, the browser in 21 s; ready 3:25 after joining. The server, warm, ran its first shard after 40 s.
- *Slow links.* A review found that an image copy could queue 24 MiB in front of Orleans' membership probes. Transfers now pace
  themselves. With the server limited to 20 Mbit/s and 200 MiB of packages plus 262 MiB of images copied from it at once: ping
  245 ms at the 95th percentile, both agents stayed members, and the images arrived after the run had ended, for the next one.
- *Housekeeping.* Runs, environment builds and what tests leave in a worktree are deleted (24 GB of test videos on one sandbox
  agent). Test processes write no core dumps.
- *Commands.* `remove-machine`; `install-agent --slots --transient`, which prints what needs root here; a drain survives a
  restart, of any machine; `wakeOnRun` also when nobody is online; exit code 2 and one line for usage and configuration
  errors; warnings for unknown `.flock.json` keys and `--host` names; certificate expiry in `doctor`, also the store's and
  the laptop's; `flock env` covers this machine; a repository on Microsoft.Testing.Platform is refused with the reason.
- *Docs* split into a guide, the design and this record; SSH hosts on a page of their own.
- Two independent reviews started the round: one of round 12's code (13 findings), one of setup, messages and docs as a first-time
  user meets them. Two more ended it: 11 findings in this round's code (the worst: a drained machine went back to work when another
  machine's agent restarted), 25 in the docs. All fixed.

| 20 Mbit/s from the server, desktop new | Result |
| --- | --- |
| Images only (postgres 17.5-alpine and 18.3) | 95.9 s and 120.6 s; ping median 71 ms, highest 100 ms |
| Packages and images at once | packages 105 s, images 144 s and 168 s; ping median 187 ms, 95th percentile 245 ms |
| Unlimited (loopback) | both images in 5.1 s |

Round 12: **Docker images from peers.** A new machine streams the images a repository's tests use straight from
a peer's Docker into its own while it builds, instead of pulling them. NEXT's set (neo4j enterprise, postgres 18.3 and
16-alpine, minio; 944 MiB on the wire, about 2.9 GB unpacked) took 20.3 s from the other agent against 39.4 s from the
registry, both three at a time. Measured with a Docker daemon per agent, which the sandbox can now do
(`FLEET_DOCKER`, `scenarios.sh images`). Decision 43; NEXT itself ran this way in round 13.

Round 11 (overnight): **networking measured, and a new machine's downloads from its peers.** Each run now reports, per
machine, how long it waited for the code, what NuGet downloaded and what came from a peer, and its cluster traffic; `flock
fleet traffic` shows any interval. The baseline showed that warm and daily runs barely touch the network (NEXT: about 7 KB/s
per agent), and that a new machine's cost is the internet: 3.9 GB of NuGet packages per machine for NEXT, about 3 GB of
Docker images and a 120 MiB browser, against 321 MiB of code that already came from a peer. Now a machine copies the packages
and browsers it lacks from a peer that has them: a new NEXT agent got 3.9 GB of packages from the other agent in 17 s and
**794.7 KiB instead of 3,901 MiB from nuget.org**, its code from the other agent too (nothing from the laptop), and was ready
2:39 after joining instead of 3:37. The run's manifest leaves the laptop once per run (NEXT daily: 587.6 KiB from the laptop
instead of 1.15 MiB). Wake-on-LAN (`flock fleet wake`, `"wakeOnRun": true`) is there, off by default. Rejected with numbers:
SSH reuse and parallel pushes (no SSH since round 10), trimming Orleans calls, sharing build output, Docker images from peers
(not measurable here). Fable reviewed rounds 10 and 11: 12 findings, all fixed. See "Networking" and "Review of round 11".

Round 10: **code and results over the cluster.** The fleet no longer uses git or SSH to move code. Each machine keeps a
content store behind a grain on its own silo; the laptop sends each file no machine has once, machines copy the rest from
each other, and agents write only the changed files into their worktrees, so builds stay incremental. TRX files come back the
same way. Gone with it: the laptop's port 7480, `git push`/`scp` at run time, machines.json as the run's admission list,
`mirror.git` on agents (fleet protocol 5; old flags only print a note). On NEXT in the sandbox: a fresh agent copied 321 MiB
**from the other agent** in 3.8 s and got only the 587 KiB manifest from the laptop; an agent whose worktree git had made
migrated with 0 of 4,972 files rewritten and built Cloud.Tests in 5 s; **5,862 passed, 0 failed in 516 s** with plain `flock
test`. A second run with one changed line sent 1.1 MiB in all, mostly the two manifests. See "Code and results".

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
- It plans by itself (no plan file, no `--shard-project`). It finds the test projects and splits long ones by test class from
  earlier runs' timings, with a remainder shard so new classes still run. A repository keeps its defaults in a checked-in
  `.flock.json`. On NEXT in the sandbox, `flock test` and a `.flock.json` of nine lines gave **5,862 passed, 0 failed**, the
  same count as NEXT's own planner. The next run split Cloud.Tests into 6 shards from the first run's timings (5,862 passed
  again; shards 191 to 245 s, one 440 s).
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
- The first run, from bare machines to the last result, is now 8 commands and one file, down from about 19 commands, a plan
  file and the laptop's IP address (counted for two machines, below). A daily run is one command (`flock test`), down from
  two, and a flock update is two (`./install.sh`, `flock test`), down from three plus one per machine. Timed in the sandbox
  from deleting the machines to the last result (`scenarios.sh firstrun`): 124 s on the final head, with every run passing
  (earlier runs 148 to 183 s). The time per step did not change; the gain is in commands and in what the owner has to know.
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

## Round 3: coordinators and transient machines

Sandbox (`scenarios.sh transient`): agent-1 and agent-2 half loaded with busy loops, agent-3 idle, four runs each.

| agent-3 | Coordinators of 4 runs |
| --- | --- |
| not transient | agent-3 2, agent-1 1, agent-2 1 (resource-optimized placement likes the idle machine) |
| transient | agent-1 4 |

Killing transient agent-3 while it ran a shard: its shard went back to the queue after 4.7 s, the run passed (57 s,
32 tests), and the coordinator activated once, at the start: no failover.

## Round 10: code and results over the cluster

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

## Rounds 3 and 4: `flock fleet add-machine`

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

## Aspire.Hosting.Testing on the fleet: runs

The guidance is in [samples/aspire-testing](../../samples/aspire-testing/README.md).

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
  - DCP labels each session network with its creator's PID and start time (`docker network create --label
    com.microsoft.developer.usvc-dev.creatorProcessId=466 … aspire-session-network-pxchrxcr-AspireTesting`).
  - On start, every DCP runs a "resource harvester" that removes non-persistent networks whose creator process it
    cannot find. Container a's DCP logged `"Removed networks":["d893eaee…"]`, which was container b's session network.
  - b's Postgres container then failed: `failed to set up container networking: network d893eaee… not found`, and
    the fixture waited out its 3 minutes.
- **Why only here.** The two simulated machines had separate PID namespaces but one Docker daemon, so each DCP saw
  the other's networks but not its processes. The flock agents (`agent-1` to `agent-3`) already run with
  `--pid host` for the same kind of PID check by flock (see "Warm environment"); the bare machines did not.
- **Fixed in the sandbox.** The bare machines now run with `--pid host`. The same two-container test with `--pid host`: both
  passed, twice in a row, with no network removed. `scenarios.sh bare` afterwards (2 min 14 s from deleting the machines to
  the last result), both machines at once: aspire-testing 6 passed in **18 s with no retry** (202 to 231 s with retries
  before), aspire-env 4 passed in 20 s with no retry, the sample 16 passed in 29 s.

Real machines each have their own Docker daemon, so this cannot happen between them. It can happen anywhere several
PID namespaces share one Docker daemon: agents in containers that mount the host's Docker socket (the Kubernetes
note below), or Aspire tests in a dev container next to tests on the host. Run such agents in the host's PID
namespace.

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
