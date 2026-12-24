# `flock ui`

`flock ui` serves a web view of this machine's runs and of the fleet, from flock itself: plain HTML, CSS and ES
modules embedded in Flock.dll (`src/Flock/Ui/wwwroot`), no framework, no build step, no Node at runtime. It reads the
files `flock test` writes, so runs never depend on it. On loopback it can also start and stop runs, drain machines and
run the fleet doctor.

```sh
flock ui                     # prints http://localhost:5180/?token=…: open that once per browser
flock ui --lan               # also on the LAN, read-only
```

The page's actions need the token flock ui prints in its URL. Opening that URL once stores it in a cookie (HttpOnly,
SameSite=Strict) and drops it from the address bar; the token stays the same across restarts (`<state>/ui-token`,
mode 0600). Without it, e.g. from the run URL `flock test` prints, the page is the same but read-only (a "read-only"
badge says how to unlock it).

![Live run](ui/run-live-dark.png)

## Pages

Three tabs (a bottom tab bar on a phone), and a theme switch (auto, dark, light; remembered per browser).

### Runs: `/` and `/runs/<runId>`

`/` follows the newest active run; the rail lists active and recent runs (a sheet on a phone).

- **Header:** repository, commit, mode (fleet, ssh, local), state, coordinator, and **Stop run** while it runs.
- **Progress:** shards done, split into passed, passed with flaky tests, failed and running; elapsed time.
- **Time left:** a forecast from the plan's `estimatedSeconds` (which `flock test` makes from class timings): running
  shards end after their estimate, queued ones go longest first to the slot that frees up first. Estimates are scaled
  by how this run's finished shards compared with theirs (shown as "estimates ×1.2"); "~" marks a scaled or guessed
  value. Plans without estimates show none.
- **Failures, at the top:** every failed test of each shard's latest attempt, from its TRX: name, shard, machine,
  attempt, first message line; open one for the message, the stack and a `dotnet test … --filter
  FullyQualifiedName=…` line to copy. A shard whose failed attempt is being retried is marked "retrying". Shards that
  failed without naming a test (crash, timeout) show their output tail. Once the run has ended with failures, **Copy
  rerun** gives `cd <repo> && flock test --plan .flock/runs/<runId>/rerun.json` (only the failed tests).
- **Timeline:** one lane per machine, one row per slot, live. Builds, attempts (passed, flaky, failed, failed and
  retried, lost), a now line; a running shard is shaded by the share of its estimate it has used and hatched once
  past it, with a dashed tail to its expected end; queued shards appear as dashed blocks where and when the forecast
  puts them. Click a failed block for that attempt's failed tests. Fleet machines show a CPU sparkline from the run's
  `machineStatus` events and the code transfer's size and time. On a phone the timeline becomes one list per machine.
- **Network** (fleet runs): per machine, where its code, NuGet packages, Playwright browsers and Docker images came from (↓ the
  client or the package feeds, ⇄ a peer, by name), how much and how fast, how long it waited until its code was
  complete, and its cluster traffic: live rates while the run goes (from each machine's counters, as
  `flock fleet traffic` reads them), the run's totals once it has ended. The header sums what left this machine
  and what moved between machines.
- **Flaky:** the tests that failed, then passed on retry.

![A run's network table: agent-c copied its code and 117.9 MiB of NuGet packages from agent-a](ui/run-network-dark.png)

<img src="ui/run-failed-phone-light.png" alt="A failed run on a phone" width="300">

### Fleet: `/fleet`

One card per machine, every 3 s: state (online, stale, offline, **draining**; transient marked), slots in use,
CPU and memory sparklines (about 10 minutes: `flock ui` samples the fleet every 5 s while a page is open), flock
version and build (**out of date** when it is not this flock's build; another fleet protocol in red), .NET and Docker,
tools present and missing, warm environments, and what it runs now. **Network:** live cluster traffic (sent and
received per second, with a sparkline), and from this machine's newest run with it: code, NuGet, browsers and Docker images by source
(the client, the feeds, or which peer) with bytes and time, and the run's cluster traffic. **Wake-on-LAN:** the MAC and
broadcast address machines.json has for it and whether `wakeOnRun` is on, and a **Wake** button while it is offline.
Machines that machines.json lists but the fleet has not seen since its machine list started appear as offline cards
with only that (and the Wake button). **Drain / Undrain** per machine. **Run doctor** runs `flock fleet doctor` (store, SSH,
agent build, .NET and tools for the repository `flock ui` was started in, Docker, linger, ports, disk, clock) and shows
each machine's findings in its card, failing checks first, each fix with a Copy button and "root" where it needs root.

A machine whose agent stopped can drop out of the fleet's machine list (the fleet grain keeps it in memory and may move
to another silo); the page keeps showing machines it saw before as offline, marked as such.

![Fleet](ui/fleet-light.png)

![Fleet networking: live cluster traffic, code and NuGet by source, Wake-on-LAN, a machine only machines.json
knows](ui/fleet-network-light.png)

### History: `/history`

Past runs of the state directory (all, or one repository): runs, pass rate, median wall time, runs with flaky tests;
a bar chart of wall time per run (coloured by outcome, median line, click opens the run); the **slowest classes**
(their time in the newest run that ran them, the change from the run before, the mean); the **flakiest tests** (in how
many runs they failed, then passed); and a table with wall time, tests, retries, mode and machines.

![History](ui/history-dark.png)

### Starting a run

**Start run** (top right) picks a repository seen in earlier runs (or a path) and where to run (auto, fleet, ssh,
local), shows the exact command, and starts `flock test` there with the same flock as `flock ui`. The run is detached
(`setsid`): it outlives `flock ui`. Its output goes to `<state>/launches/<id>.log`; when it ends with an error before
its run shows up (no machine, no test project), the page shows that output.

## API

Read: `GET /api/runs`, `/api/runs/{id}`, `/api/runs/{id}/stream`, `/api/runs/{id}/shards/{shard}/failures`
([events.md](events.md)), and:

| Endpoint | Returns |
| --- | --- |
| `GET /api/config` | `actions` (false with `--lan`), flock version, build and protocol, modes, the `flock test` command per mode |
| `GET /api/history[?repo=&limit=]` | `runs` (digests: state, mode, wall time, counts, retries, machines, flaky tests, failed shards), `slowestClasses`, `flakiestTests`, `repos` |
| `GET /api/runs/{id}/failures` | `tests` (with `fullyQualifiedName`, `message`, `stackTrace`, `command`), `shards` (failed without a test), `retrying`, `rerunCommand`, `rerunPlan` |
| `GET /api/fleet` | as before, plus `wakeOnRun`, and per machine `samples` (cpu, memory, busy), `rates` (sent and received bytes per second), `wake` (mac, broadcast), `lastTransfer` (with `sources`), `lastNuget`, `lastBrowsers`, `lastImages`, `lastTraffic`, and `draining`, `protocol`, `build`, `traffic` (counters), `gone`, `registered` |
| `GET /api/launches` | runs this `flock ui` started: running, exit code, output tail |

Actions (`POST`, JSON body, header `X-Flock-Action: 1`):

| Endpoint | Does |
| --- | --- |
| `/api/runs` `{repo, mode}` | starts `flock test` in `repo` (an absolute path to a git work tree); 202 with the launch |
| `/api/runs/{id}/stop` | SIGTERM to the run's flock process: it cancels and cleans up, as with Ctrl-C |
| `/api/fleet/machines/{name}/drain` `{drain}` | `flock fleet drain <name> [--off]` |
| `/api/fleet/doctor` `{repo?}` | `flock fleet doctor`, as JSON |
| `/api/fleet/machines/{name}/wake` | `flock fleet wake <name>` (a machine with a MAC in machines.json) |

## Decisions

1. **No framework, no build step.** The page is seven small ES modules and one stylesheet, embedded as before. It
   stays dependency-free and CI needs nothing new. Charts are hand-written SVG.
2. **Actions only on loopback, only from the page, only with the token.** `--lan` stays read-only (403 on every
   action; the buttons are hidden). On loopback a POST needs the token cookie (other local users can reach loopback
   too, but cannot read `ui-token`), the `X-Flock-Action` header, which a cross-site form cannot send (a script would
   need a CORS preflight this server never answers), and an `Origin`, when sent, that is this server. Host header
   checks (DNS rebinding) are as before. Reading stays open on loopback, as before.
3. **Draining is fleet state, set by the machine grain.** `MachineStatus` gets an appended `Draining` (wire-compatible),
   filled by `MachineGrain` from its drain flag on every report and pushed to the fleet grain at once on a change, so
   `flock fleet status` (state `draining`) and the page see it immediately. A drain still lasts until the agent's
   machine grain goes (as before).
4. **Stop is SIGTERM to `meta.json`'s pid,** with the pid-reuse guard `RunStore` already has; flock's handler cancels
   and cleans up. Only runs started on this machine.
5. **Start reuses this flock** (`dotnet Flock.dll` or the tool) with `--fleet-file` passed on, detached, its output in
   the state directory. Any absolute path to a git work tree is accepted: the page is loopback-only and runs as you.
6. **Failures come from the TRX files on the server** (`RunFailures`), fetched when an attempt ends badly or the run ends,
   not on a timer.
7. **The forecast is client-side** from the events alone; no new event, no server state.
8. **History digests are cached per run** by events.jsonl size and time (`RunHistory`); `/api/runs` now caches its
   per-run counts the same way instead of re-reading every recent run every 3 s.
9. **Sparklines are sampled by `flock ui`** (every 5 s while a page was open in the last 5 minutes), not stored by the
   fleet: no grain or protocol change.
10. **The doctor runs in `flock ui`'s directory** (the repository it checks .NET and tools for), on demand, because it
    SSHes to every machine.
11. **Network figures come from what the runs already record** (round 12). `codeTransferred` and `toolsInstalled` now
    say where the bytes came from (`sources`): the client had that per peer (`SyncReport.FromPeers`) and the agent
    per browser, and only wrote totals or text. Live rates are two readings of each machine's cluster counters
    (`IContentGrain.Traffic`, what `flock fleet traffic` reads), at least 2 s apart, taken whenever the fleet view is
    sampled; a machine that does not answer in 3 s has no reading that time. A restarted agent's counters start
    again, and the rate with them.
12. **Wake-on-LAN from the page is a button, not automatic.** It sends what `flock fleet wake` sends; `wakeOnRun`
    stays the owner's fleet.json switch (decision 41 of [fleet-design.md](fleet-design.md)).
13. **No current test per shard** (round 12): see below.

## Not built, or degraded

- **Current test per shard:** not built; it is not cheap or safe in the run path as it is. What it would take:
  - *A source of "test started".* The shard runs `dotnet test` with only the TRX logger (`TestRun.ShardCommand`).
    VSTest's console logger prints a test when it has *finished*, not when it starts, so the best it gives is the
    last finished test and a count. A real "now running" needs flock's own VSTest logger assembly shipped to every
    machine and passed with `--test-adapter-path`, coupled to each repository's test SDK version.
  - *Reading it while the shard runs.* The job's output goes to `$FLOCK_HOME/runs/<run>/<job>.log` on the machine
    and is read once, at the end (`Remote.RunJobAsync`, the last 80 lines on failure). SSH mode would need another
    connection per shard every few seconds to tail it.
  - *Carrying it to the client.* In fleet mode agents' events go through `IRunGrain.AppendEvents`, and every call
    writes the run's whole state, its event list included, to Redis (`MutateAsync` → `WriteStateAsync`). One
    progress event per shard every few seconds (NEXT: 12 shards over about 500 s, about 1,200 events) would mean
    as many writes of a growing state, during the run, on the store every machine depends on. A safe version needs
    an unpersisted side channel on the run grain (or a stream), which is a protocol change.

  The timeline shows each running shard's time against its estimate (shaded, hatched past it) instead.
- **Client traffic:** the client logs its own cluster traffic and result bytes but writes no event for them; the
  run's network header sums the machines' sources instead.
- **Browsers in the sandbox:** the sandbox's sample requires no Playwright browser, so the Browsers column stays empty
  there (tested with an API test).
- **Sparkline history across restarts of `flock ui`:** kept in memory only.
- **Starting runs on Windows:** returns an error (`setsid` and `kill` are POSIX).
- **Failed tests across runs** in History: events carry flaky test names but not failed ones (those are in each run's
  TRX files); History shows failed shards per run and the flakiest tests.

## Review

The layout and information hierarchy were proposed by a Fable agent from the code before building (routes, what is
primary per page, which wishes the data cannot feed: current test per shard, draining, push bytes). A second Fable
agent reviewed the code diff; all eleven findings were fixed:

| Finding | Fix |
| --- | --- |
| Any local process could start runs, stop them and drain machines through loopback | the token cookie (decision 2); test `Actions_need_the_token_cookie_which_the_printed_url_sets` |
| History and Fleet stayed blank after navigating away and back (render cache not reset for the new element) | cache reset with the page |
| A killed run older than the list's 20 showed as running forever | the stream's end without `runFinished` means interrupted |
| A machine name was not escaped in the queue chip's tooltip | escaped |
| An unknown run id showed "Loading" above the previous run's panels | "No run …" and the panels cleared |
| Fleet, history and run-list polls could pile up behind a slow fleet | one request at a time per poll |
| Drain button stayed disabled after a failed drain | card drawn again after the call |
| `flock fleet status` column too narrow for `draining*` | STATE column 9 wide |
| `flock fleet doctor` printed nothing until all machines were checked | header and store line print first again |
| sandbox agents got an empty NuGet cache (`HOME` changed before `$HOME` was read) | resolved first |
| the copied start command did not quote the repository path | quoted |

### Round 12 (networking)

A Fable agent reviewed the networking diff; no high findings, all eight fixed:

| Finding | Fix |
| --- | --- |
| Doctor results vanished for machines only machines.json knows | their cards show the checks |
| A broken machines.json (a name twice, an unreadable file) made the fleet view say "lost the fleet" and reconnect on every poll | machines.json is read apart from the fleet and never fails it; the first entry of a name counts (test) |
| No Wake button when the fleet cannot be reached (the store's machine asleep) | machines.json's machines are listed with every answer, also without the fleet (test) |
| A stale rate showed as current; the first reading after an idle page averaged the whole gap | the page drops rates older than 20 s; readings more than 30 s apart give no rate (test) |
| Live rates of one run showed on other runs | cleared on run change, shown only while a fleet run is live |
| A suspended but still "online" machine added 3 s to every fleet read | a machine that did not answer is not asked again for 30 s |
| Browser copies: the fleet card kept the last event, the run page all of them | both show all of the run's copies (test) |
| Wake said "sent" when no packet went out | `WakeOnLan.SendAsync` returns how many sends worked; none is an error |

## Working on it

`sandbox/ui/ui-fleet.sh` runs a small fleet on this machine without touching `~/.config/flock` or the fleet sandbox:
Redis (TLS, port 6490) in one container and three agents as plain processes (agent-a 2 slots, agent-b and agent-c 1),
plus a demo copy of `sandbox/sample` whose Payments test fails once and passes on retry (a flaky test in every run)
and, with `--fail`, a Billing test that always fails.

```sh
sandbox/ui/ui-fleet.sh setup && sandbox/ui/ui-fleet.sh up
sandbox/ui/ui-fleet.sh stop agent-c; sandbox/ui/ui-fleet.sh run   # a and b build and offer their packages
sandbox/ui/ui-fleet.sh start agent-c              # its own empty NuGet folder: the next run copies from a peer
sandbox/ui/ui-fleet.sh run                        # a passing run with one flaky test
sandbox/ui/ui-fleet.sh run --fail                 # a failed test and retries
PLAN=plan-12.json sandbox/ui/ui-fleet.sh run      # 12 shards: long enough to watch live
sandbox/ui/ui-fleet.sh drain agent-b; sandbox/ui/ui-fleet.sh stop agent-c
sandbox/ui/ui-fleet.sh ui                         # prints http://localhost:5280/?token=…
node sandbox/ui/shots.mjs '<that URL>' shots / /fleet /history   # both themes, laptop and phone
```

`shots.mjs` needs the `playwright` package (`npm i playwright` in a scratch directory; `FLOCK_UI_CHROME` points it at
another Chromium) and fails on console errors, failed requests and pages wider than the screen.
API tests: `tests/Flock.Tests/UiApiTests.cs` and `UiServerTests.cs`; the drain flag in `RunGrainTests`.
