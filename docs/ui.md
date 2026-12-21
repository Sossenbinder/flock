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
- **Flaky:** the tests that failed, then passed on retry.

<img src="ui/run-failed-phone-light.png" alt="A failed run on a phone" width="300">

### Fleet: `/fleet`

One card per machine, every 3 s: state (online, stale, offline, **draining**; transient marked), slots in use,
CPU and memory sparklines (about 10 minutes: `flock ui` samples the fleet every 5 s while a page is open), flock
version and build (**out of date** when it is not this flock's build; another fleet protocol in red), .NET and Docker,
tools present and missing, warm environments, the last code transfer to it from this machine's runs (bytes, seconds,
rate), and what it runs now. **Drain / Undrain** per machine. **Run doctor** runs `flock fleet doctor` (store, SSH,
agent build, .NET and tools for the repository `flock ui` was started in, Docker, linger, ports, disk, clock) and shows
each machine's findings in its card, failing checks first, each fix with a Copy button and "root" where it needs root.

A machine whose agent stopped can drop out of the fleet's machine list (the fleet grain keeps it in memory and may move
to another silo); the page keeps showing machines it saw before as offline, marked as such.

![Fleet](ui/fleet-light.png)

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
| `GET /api/fleet` | as before, plus per machine `samples` (cpu, memory, busy), `lastTransfer`, and `draining`, `protocol`, `build`, `gone` |
| `GET /api/launches` | runs this `flock ui` started: running, exit code, output tail |

Actions (`POST`, JSON body, header `X-Flock-Action: 1`):

| Endpoint | Does |
| --- | --- |
| `/api/runs` `{repo, mode}` | starts `flock test` in `repo` (an absolute path to a git work tree); 202 with the launch |
| `/api/runs/{id}/stop` | SIGTERM to the run's flock process: it cancels and cleans up, as with Ctrl-C |
| `/api/fleet/machines/{name}/drain` `{drain}` | `flock fleet drain <name> [--off]` |
| `/api/fleet/doctor` `{repo?}` | `flock fleet doctor`, as JSON |

## Decisions

1. **No framework, no build step.** The page is five small ES modules and one stylesheet, embedded as before. It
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

## Not built, or degraded

- **Current test per shard:** no data. Shards run `dotnet test` with the TRX logger and the TRX arrives when the shard
  ends; nothing reports tests as they run. The timeline shows elapsed against the estimate instead. Doing it needs
  a test logger that streams results from each machine: a change to the run path, not the UI.
- **Bytes of a push run's transfer:** a push run's `codeTransferred` has the time but not the size (the size is
  only in the log); the card shows what the event has. The networking work (fleet-orleans) changes transfers anyway.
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

## Working on it

`sandbox/ui/ui-fleet.sh` runs a small fleet on this machine without touching `~/.config/flock` or the fleet sandbox:
Redis (TLS, port 6490) in one container and three agents as plain processes (agent-a 2 slots, agent-b and agent-c 1),
plus a demo copy of `sandbox/sample` whose Payments test fails once and passes on retry (a flaky test in every run)
and, with `--fail`, a Billing test that always fails.

```sh
sandbox/ui/ui-fleet.sh setup && sandbox/ui/ui-fleet.sh up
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
