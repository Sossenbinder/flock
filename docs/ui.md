# `flock ui`

`flock ui` serves a web view of this machine's runs and of the fleet, from flock itself: plain HTML, CSS and ES modules
embedded in Flock.dll (`src/Flock/Ui/wwwroot`), no framework, no build step, no Node at runtime. It reads the files `flock
test` writes, so runs never depend on it. On loopback it can also start and stop runs, drain machines and run the fleet
doctor.

```sh
flock ui                     # prints http://localhost:5180/?token=…: open that once per browser
flock ui --lan               # also on the LAN, read-only
```

The page's actions need the token flock ui prints in its URL. Opening that URL once stores it in a cookie (HttpOnly,
SameSite=Strict) and drops it from the address bar; the token stays the same across restarts (`<state>/ui-token`, mode 0600).
Without it, e.g. from the run URL `flock test` prints, the page is the same but read-only (a "read-only" badge says how to
unlock it).

![Live run](ui/run-live-dark.png)

## Pages

Three tabs (a bottom tab bar on a phone), and a theme switch (auto, dark, light; remembered per browser).

### Runs: `/` and `/runs/<runId>`

`/` follows the newest active run; the rail lists active and recent runs (a sheet on a phone).

- **Header:** repository, commit, mode (fleet, ssh, local), state, coordinator, and **Stop run** while it runs.
- **Progress:** shards done, split into passed, passed with flaky tests, failed and running; elapsed time.
- **Time left:** a forecast from the plan's `estimatedSeconds` (which `flock test` makes from class timings): running shards
  end after their estimate, queued ones go longest first to the slot that frees up first. Estimates are scaled by how this
  run's finished shards compared with theirs (shown as "estimates ×1.2"); "~" marks a scaled or guessed value. Plans without
  estimates show none.
- **Failures, at the top:** every failed test of each shard's latest attempt, from its TRX: name, shard, machine, attempt,
  first message line; open one for the message, the stack and a `dotnet test … --filter FullyQualifiedName=…` line to copy. A
  shard whose failed attempt is being retried is marked "retrying". Shards that failed without naming a test (crash, timeout)
  show their output tail. Once the run has ended with failures, **Copy rerun** gives `cd <repo> && flock test --plan
  .flock/runs/<runId>/rerun.json` (only the failed tests).
- **Timeline:** one lane per machine, one row per slot, live. Builds, attempts (passed, flaky, failed, failed and retried,
  lost), a now line; a running shard is shaded by the share of its estimate it has used and hatched once past it, with a
  dashed tail to its expected end; queued shards appear as dashed blocks where and when the forecast puts them. Click a
  failed block for that attempt's failed tests. Fleet machines show a CPU sparkline from the run's `machineStatus` events and
  the code transfer's size and time. On a phone the timeline becomes one list per machine.
- **Network** (fleet runs): per machine, where its code, NuGet packages, Playwright browsers and Docker images came from (↓
  the client or the package feeds, ⇄ a peer, by name), how much and how fast, how long it waited until its code was complete,
  and its cluster traffic: live rates while the run goes (from each machine's counters, as `flock fleet traffic` reads them),
  the run's totals once it has ended. The header sums what left this machine and what moved between machines.
- **Flaky:** the tests that failed, then passed on retry.

![A run's network table: agent-c copied its code and 117.9 MiB of NuGet packages from agent-a](ui/run-network-dark.png)

<img src="ui/run-failed-phone-light.png" alt="A failed run on a phone" width="300">

### Fleet: `/fleet`

One card per machine, every 3 s: state (online, stale, offline, **draining**; transient marked), slots in use, CPU and memory
sparklines (about 10 minutes: `flock ui` samples the fleet every 5 s while a page is open), flock version and build (**out of
date** when it is not this flock's build; another fleet protocol in red), .NET and Docker, tools present and missing, warm
environments, and what it runs now. **Network:** live cluster traffic (sent and received per second, with a sparkline), and
from this machine's newest run with it: code, NuGet, browsers and Docker images by source (the client, the feeds, or which
peer) with bytes and time, and the run's cluster traffic. **Wake-on-LAN:** the MAC and broadcast address machines.json has
for it and whether `wakeOnRun` is on, and a **Wake** button while it is offline. Machines that machines.json lists but the
fleet has not seen since its machine list started appear as offline cards with only that (and the Wake button). **Drain /
Undrain** per machine. **Run doctor** runs `flock fleet doctor` (store, SSH, agent build, .NET and tools for the repository
`flock ui` was started in, Docker, linger, ports, disk, clock) and shows each machine's findings in its card, failing checks
first, each fix with a Copy button and "root" where it needs root.

A machine whose agent stopped can drop out of the fleet's machine list (the fleet grain keeps it in memory and may move to
another silo); the page keeps showing machines it saw before as offline, marked as such.

![Fleet](ui/fleet-light.png)

![Fleet networking: live cluster traffic, code and NuGet by source, Wake-on-LAN, a machine only machines.json
knows](ui/fleet-network-light.png)

### History: `/history`

Past runs of the state directory (all, or one repository): runs, pass rate, median wall time, runs with flaky tests; a bar
chart of wall time per run (coloured by outcome, median line, click opens the run); the **slowest classes** (their time in
the newest run that ran them, the change from the run before, the mean); the **flakiest tests** (in how many runs they
failed, then passed); and a table with wall time, tests, retries, mode and machines.

![History](ui/history-dark.png)

### Starting a run

**Start run** (top right) picks a repository seen in earlier runs (or a path) and where to run (auto, fleet, ssh, local),
shows the exact command, and starts `flock test` there with the same flock as `flock ui`. The run is detached (`setsid`): it
outlives `flock ui`. Its output goes to `<state>/launches/<id>.log`; when it ends with an error before its run shows up (no
machine, no test project), the page shows that output.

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

## Design notes

- **No framework, no build step.** Small ES modules and one stylesheet, embedded in the tool. Charts are hand-written SVG.
- **Actions only on loopback, only from the page, only with the token.** `--lan` is read-only (403 on every action; the
  buttons are hidden). On loopback a POST needs the token cookie (other local users can reach loopback too, but cannot read
  `ui-token`), the `X-Flock-Action` header, which a cross-site form cannot send, and an `Origin`, when sent, that is this
  server. The Host header is checked against DNS rebinding.
- **Stop is SIGTERM to the run's process**; flock's handler cancels and cleans up. Only runs started on this machine.
- **Start reuses this flock**, detached. Any absolute path to a git work tree is accepted: the page is yours and runs as you.
- **Sparklines and live rates are sampled by `flock ui`** while a page is open, not stored by the fleet.
- **The doctor runs on demand**, because it connects to every machine over SSH.

Not there:

- **The test a shard is running now.** VSTest's console logger names a test when it has finished, so this needs a logger of
  flock's own on every machine. The timeline shows each running shard's time against its estimate instead.
- **Failed tests across runs.** History shows failed shards per run and the flakiest tests; the failed ones are in each run's
  TRX files.
- **Starting runs on Windows.**

## Working on it

`sandbox/ui/ui-fleet.sh` runs a small fleet on this machine without touching `~/.config/flock` or the fleet sandbox: Redis
(TLS, port 6490) in one container and three agents as plain processes (agent-a 2 slots, agent-b and agent-c 1), plus a demo
copy of `sandbox/sample` whose Payments test fails once and passes on retry (a flaky test in every run) and, with `--fail`, a
Billing test that always fails.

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

`shots.mjs` needs the `playwright` package (`npm i playwright` in a scratch directory; `FLOCK_UI_CHROME` points it at another
Chromium) and fails on console errors, failed requests and pages wider than the screen. API tests:
`tests/Flock.Tests/UiApiTests.cs` and `UiServerTests.cs`; the drain flag in `RunGrainTests`.
