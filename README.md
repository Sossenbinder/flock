# Flock

Run a repository's .NET tests across your own machines. In the repository, `flock test` snapshots your working tree
(uncommitted changes included), splits its test projects into shards by the timings of earlier runs, sends the code to every
machine, builds there, hands the shards out from one queue, longest first, and brings back one result table and the TRX files.

| Where tests run | Set up | Good for |
| --- | --- | --- |
| this machine | nothing | trying it out; splitting long projects |
| [a fleet](docs/fleet.md): an agent on each machine | one command per machine, plus one line for what needs root; about ten minutes | machines that come and go, warm Aspire environments, large repositories |
| [SSH hosts](docs/ssh-hosts.md) | a list of hosts | one or two machines, no service running on them |

More: [the web UI](docs/ui.md) · [warm test environments](docs/warm-env.md) · [plan format](docs/plan-schema.md) ·
[events and API](docs/events.md) · [how the fleet works and why](docs/fleet-design.md) · [history](docs/history/fleet-rounds.md)

## Install

Linux, with the .NET 10 SDK, in a clone of this repository:

```sh
./install.sh    # build, install as a global .NET tool, put ~/.dotnet/tools first on PATH; then open a new shell
```

Then go to your own repository and run `flock test`. Its tests have to run with VSTest, the default of `dotnet test`; a
repository whose `global.json` selects Microsoft.Testing.Platform (as this one's does) cannot run with flock yet.

Run `./install.sh` again after every change to flock; each build gets its own version, and fleet agents pick it up on the
next `flock test`. util-linux also has a command called `flock`, so the script puts `~/.dotnet/tools` first on `PATH` in your
shell's startup file when a new shell would find the other one (`--no-path` only prints the line). `flock --version` tells
which one you have: this one prints `0.1.0-dev.<timestamp>`.

## `flock test`

In a repository, `flock test` makes its own plan. It snapshots the working tree (uncommitted and untracked files included,
ignored ones not) without touching your index, HEAD or stash.

- **Test projects**: every `.csproj` in the snapshot whose MSBuild evaluation says `IsTestProject` (read from the
  project file when evaluation says nothing, e.g. before a restore). The answer is cached in `.flock/` until a project,
  props or targets file changes.
- **Shards**: one per test project on the first run. After that, a project whose tests take longer than `shardSeconds`
  (default 240, start-up included) is split by test class, sized from the timings of earlier runs
  (`.flock/timings.json`, updated after every run). The last shard of a split project runs every class the others do
  not list, so a class added since still runs.
- **Where**: the [fleet](docs/fleet.md) when one of its agents is online; else the [SSH hosts](docs/ssh-hosts.md) of
  `~/.config/flock/hosts.json`; else this machine alone (a slot per 8 CPUs, at most 4). The first line says which and why.
  `--fleet`, `--ssh` or `--local` force one.
- **Retries**: a failed shard runs once more, on another machine if there is one, and only its failed tests. A test that
  passes then counts as passed and is listed as flaky.

After 60 s without a line, the terminal says where the run stands ("progress: 3 of 10 shards done, 2 running (Cloud.Tests-4
on server, …)"). Results are in `.flock/runs/<runId>/` (`<machine>/*.trx`, `plan.json`; `.flock/` ignores itself). A failed
run prints the command that runs only what failed: `flock test --plan .flock/runs/<runId>/rerun.json`.

A repository can check in `.flock.json` with its defaults (every field optional):

```jsonc
{
  "repoName": "NEXT",                            // ~/.flock/<repoName>/ on each machine (default: the directory name)
  "runsettings": "src/tests.runsettings",       // base runsettings for every shard
  "filter": "Category!=FlakyIntegrationTest",   // ANDed with every shard's filter
  "environment": { "appHost": "src/tests/Leagues.Tests.AppHost/Leagues.Tests.AppHost.csproj" },  // docs/warm-env.md
  "requires": [],                                // tools every shard needs (docs/plan-schema.md)
  "shardSeconds": 240,                           // aim for shards this long (start-up included)
  "projects": {                                  // per test project (csproj name without extension)
    "Cloud.Tests": { "requires": ["ffmpeg", "~/.cache/ms-playwright/chromium_headless_shell-1248"], "shards": 6 }
  },
  "exclude": ["Some.Slow.Tests"],                // test projects to leave out
  "testProjects": null                           // or a list of .csproj paths instead of finding them
}
```

`--plan <file>` still runs a plan made elsewhere ([docs/plan-schema.md](docs/plan-schema.md)).

## Commands

```sh
flock test [--fleet|--ssh|--local]   # plan and run; exit 0 when every test passed
           [--host desktop,server]   # only these machines
           [--plan plan.json]        # a plan made elsewhere (docs/plan-schema.md), or a failed run's rerun.json
           [--json]                  # the summary as JSON, also in summary.json
           [--include-busy]          # SSH hosts: also those with a high load
           [--agent-wait 120]        # fleet: give up after this many seconds without an agent
flock plan [--out plan.json]         # print (or write) the plan, run nothing
flock ui [--port 5180] [--lan]       # runs, machines and history in the browser
flock fleet add-machine|status|doctor|update|drain|wake|traffic|remove-machine|…   # docs/fleet.md
flock env status [--host a,b] [--repo NEXT]              # warm environments per machine: ready, uptime, dashboard
flock env down   [--host a,b] [--repo NEXT] [--purge]    # stop them; --purge also removes their containers and volumes
flock hosts setup, flock doctor                          # SSH hosts (docs/ssh-hosts.md)
```

Exit codes: 0 passed, 1 failed (tests, or a check that found a problem), 2 wrong usage or configuration, 130 cancelled.

## The live view

`flock ui` prints a URL with a token and shows every run of this machine, also ones that started before it or are over:

- **Runs:** progress, time left, the failed tests with message, stack and a command to rerun each, a timeline per machine and slot,
  and Stop.
- **Fleet:** a card per machine (state, CPU, memory, slots, tools, warm environments, network), Drain, Wake, and `flock fleet doctor`
  with fixes to copy.
- **History:** wall time per run, pass rate, slowest classes and flakiest tests.

In the browser that opened the URL it can also start and stop runs. `--lan` lets other devices watch, read-only.

## Warm test environment

flock can keep a test AppHost (Aspire) running on each machine, so shards share its Postgres or Neo4j, each with a database of its own,
instead of starting containers. Name it in `.flock.json` (`environment.appHost`): [docs/warm-env.md](docs/warm-env.md). To try it, run
`samples/aspire-env/run.sh` twice (needs Docker); the second run reuses the environment.

## Development

```sh
dotnet build Flock.slnx
dotnet test --solution Flock.slnx   # xUnit v3 on Microsoft.Testing.Platform (global.json)
```

CI (`.github/workflows/ci.yml`) does the same on every push; every async test has its own limit of 120 s.

For what needs several machines there are four sandboxes, all in Docker on one machine:

| | Shows |
| --- | --- |
| [sandbox/](sandbox/README.md) | SSH mode: two hosts and a client, started by an Aspire AppHost |
| [sandbox/fleet/](sandbox/fleet/README.md) | the fleet: three agents with CPU and memory limits, and scripted scenarios (`scenarios.sh`): kill, pause, join, churn, updates, … |
| [sandbox/machines/](sandbox/machines/README.md) | whole machines with systemd, firewall and a Docker daemon each: the setup in docs/fleet.md taken literally, reboots, slow links |
| [sandbox/ui/](docs/ui.md#working-on-it) | the UI: a small fleet of local processes and `shots.mjs`, which takes screenshots of every page |
