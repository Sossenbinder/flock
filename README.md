# Flock

Run a repository's .NET tests across your own machines. In the repository, `flock test` snapshots your working tree
(uncommitted changes included), plans shards from its test projects and the timings of earlier runs, sends the code to
every machine with git, builds there, hands shards out from one queue, longest first, and brings back one result table
and the TRX files. It runs on the fleet when agents are online, else on the SSH hosts of hosts.json, else on this
machine alone. `flock ui` shows the run live, the fleet and the history of runs.

- Design: [docs/outline.md](docs/outline.md)
- Web UI: [docs/ui.md](docs/ui.md)
- Plan format: [docs/plan-schema.md](docs/plan-schema.md)
- Run events and the UI's API: [docs/events.md](docs/events.md)

## Install

Needs the .NET 10 SDK (or runtime plus ASP.NET Core runtime 10 for the installed tool).

```sh
./install.sh    # build, install as a global .NET tool (command: flock), put ~/.dotnet/tools first on PATH
```

Run it again after every change. Each build gets its own version (`0.1.0-dev.<timestamp>`), because `dotnet tool
update` keeps an installed build when the version is the same. util-linux also has a `flock` (`/usr/bin/flock`), so the
script puts `~/.dotnet/tools` first in your shell's startup file (fish: `fish_add_path -m`; zsh/bash: `~/.zshrc`,
`~/.bashrc`) when a new shell would find the other one; `--no-path` only prints the line. Fleet agents pick the new
build up on your next `flock test`.

## `flock test` with nothing else

In a repository, `flock test` makes its own plan:

- **Test projects**: every `.csproj` in the snapshot whose MSBuild evaluation says `IsTestProject` (read from the
  project file when evaluation says nothing, e.g. before a restore). The answer is cached in `.flock/` until a project,
  props or targets file changes.
- **Shards**: one per test project on the first run (unless the TRX files of earlier flock runs give timings). After that, a project whose tests take longer than `shardSeconds`
  (default 240, start-up included) is split by test class, sized from the class timings and shard wall times of earlier runs
  (`.flock/timings.json`, updated after every run). The last shard of a split project runs every class the others do
  not list, so a class added since still runs.
- **Where**: the fleet when `~/.config/flock/fleet.json` exists and an agent of this flock's protocol is online; else
  the SSH hosts of `~/.config/flock/hosts.json`; else this machine alone (a slot per 8 CPUs, at most 4). The first line
  says which and why. `--fleet`, `--ssh` or `--local` force one.

After 60 s without a line, the terminal says where the run stands ("progress: 3 of 10 shards done, 2 running
(Cloud.Tests-4 on server, …)"). The plan of each run is in `.flock/runs/<runId>/plan.json`. When a run fails, it also writes `rerun.json` with only the
failed tests (and shards that did not finish) and prints `next: flock test --plan .flock/runs/<runId>/rerun.json`.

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

## Hosts

`~/.config/flock/hosts.json` (start from [samples/hosts.json](samples/hosts.json)):

```json
[
  { "name": "desktop", "ssh": "stefan@192.168.178.71", "slots": 2 },
  { "name": "laptop", "ssh": "stefan@192.168.178.91", "slots": 1, "dotnet": "~/.dotnet/dotnet" },
  { "name": "local", "slots": 1, "dotnet": "~/.dotnet/dotnet" }
]
```

- An entry without `ssh` is the machine flock runs on (at most one).
- `slots` is how many shards a host runs at once. Each shard starts its own containers, so keep it low.
- `dotnet` (optional) is the dotnet executable on that host. When it is a path, commands on that host run with
  `DOTNET_ROOT` set to its directory and that directory first on `PATH`. `~/` means the host user's home.
- SSH runs with `BatchMode=yes`: keys must work without prompts and host keys must already be in `known_hosts`.
- Hosts need `bash`, `git`, `flock`/`setsid` (util-linux), `dotnet` and `docker`. `flock hosts setup` (below)
  installs .NET without root and prints the rest as commands.
  This tool's `flock` command shares its name with util-linux `flock`; the host scripts always call the system one
  (`command -p flock`), so installing the tool on a host is safe. In your own shell, whichever comes first on `PATH`
  wins, and `dotnet tool install --global` appends `~/.dotnet/tools` to the end, so `flock` is util-linux's until you
  put it first (`flock fleet init` then fails with "flock: failed to execute init"). Check with `command -v flock`;
  fish: `fish_add_path -m ~/.dotnet/tools`; bash/zsh: `export PATH="$HOME/.dotnet/tools:$PATH"` in your rc file.

`--hosts-file <path>` uses another config.

### Setting up a host

```sh
flock hosts setup [--host desktop]   # run inside the repository; --plan p.json to read another plan's projects
```

For each host, over SSH and without sudo:

- Installs into `~/.dotnet` (with [dotnet-install.sh](https://dot.net/v1/dotnet-install.sh), downloaded on the host)
  the SDK the repo's `global.json` asks for, honoring its `rollForward` (pinned policies get that exact version,
  the others the newest SDK of the allowed line). Without a `global.json` version: the newest SDK of the highest
  `netX.Y` the plan's test projects target. Then the `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` runtimes
  of the test projects' other target frameworks. Target frameworks are evaluated with MSBuild on this machine, or read
  from the project file and the `Directory.Build.props` files above it when that fails.
- Leaves the host alone when the dotnet flock already uses there has everything. When it installed into
  `~/.dotnet` but `hosts.json` points elsewhere, it says to set `"dotnet": "~/.dotnet/dotnet"`.
- Checks git, util-linux (`flock`, `setsid`), `curl` or `wget`, and docker (installed, daemon running, user in the
  `docker` group). Anything that needs root is printed as exact commands for the host's package manager (pacman,
  apt-get, dnf, zypper, apk), not run.
- When SSH itself fails it says why (timed out, refused, key not authorized, unknown host key, name does not resolve)
  and prints the commands for the host's console (start sshd, open port 22) and for this machine (`ssh-copy-id`).

It only installs what is missing, so it is safe to run again; a host that is ready takes about a second. Exit 0
when every selected host is ready, 1 otherwise.

## Commands

```sh
flock doctor                      # SSH, git, dotnet SDKs, docker per host; exit 1 on any FAIL
flock hosts setup                 # install .NET into ~/.dotnet on each host, print what needs root
                  [--host desktop]
flock test                        # plan and run the repository's tests; exit 0 if every shard passed, 1 otherwise
           [--plan plan.json]     # a plan made elsewhere instead
           [--fleet|--ssh|--local]  # where (default: the fleet if an agent is online, else hosts.json, else here)
           [--json]               # print the summary as JSON (and write summary.json)
           [--host desktop,local] # only these hosts
           [--include-busy]       # also use hosts with loadavg1 >= 0.75 x CPUs
```

```sh
flock env status [--host a,b]     # warm environments per host: repo, envKey, AppHost alive/ready, uptime, dashboard
                 [--repo NEXT]    # only this repo's (the plan's repoName); default: every repo
flock env down [--host a,b]       # stop their AppHosts (persistent containers keep running)
               [--repo NEXT]      # only this repo's, leaving other projects' environments warm
               [--purge]          # also remove the containers and volumes those AppHosts created
```

```sh
flock ui                          # runs, fleet and history; prints http://localhost:5180/?token=… (the token unlocks actions)
         [--port 5180]
         [--lan]                  # listen on 0.0.0.0 and print the LAN URLs (read-only)
```

Exit codes: 0 passed, 1 failed, 2 usage or config error, 130 cancelled.

Run `flock test` inside the repository. It snapshots the working tree (uncommitted and untracked files
included, ignored files excluded) without touching your index, HEAD or stash, and writes results to
`.flock/runs/<runId>/` (`<host>/*.trx`, `class-timings.json`, `summary.json` with `--json`). `.flock/` ignores
itself.

## Live run view

`flock test` records every state change in `~/.local/state/flock/runs/<runId>/events.jsonl`, for every run, and prints
the run's URL (`http://localhost:5180/runs/<runId>`) when it starts. `flock ui` serves the view from the same files;
start it before, during or after a run, the run itself never depends on it. Three pages ([docs/ui.md](docs/ui.md)):

- **Runs:** progress, time left (from the plan's class-timing estimates), the failed tests at the top with message,
  stack and a command to rerun each, a live timeline per machine and slot with retries and flaky tests marked and a
  forecast of the queued shards, and Stop.
- **Fleet:** a card per machine (online, draining, transient; CPU and memory sparklines; slots; build out of date;
  tools; warm environments; last code transfer), Drain/Undrain, and `flock fleet doctor` with copyable fixes.
- **History:** wall time per run, pass rate, slowest classes and flakiest tests across runs.

On loopback, in a browser that opened the URL `flock ui` printed (it carries a token), the page can also start `flock
test` in a repository (auto, fleet, SSH or local), stop runs and drain machines. `--lan` is read-only.
Light and dark themes; it works on a phone. Event format and API: [docs/events.md](docs/events.md), [docs/ui.md](docs/ui.md).

## Fleet mode (Orleans)

Instead of SSH, every machine can run `flock agent`: an Orleans silo that publishes the machine's live resources
(CPUs, load, free memory, slots, docker, dotnet, warm environments) and pulls shards while it has capacity, so
machines can join and leave mid-run and a run survives a machine dying mid-shard. `flock test` (on its own when an agent
is online, or with `--fleet`) connects as an Orleans client. Code and results travel over that same connection: each
machine keeps a content store (one file per git blob id) behind a grain on its own silo, the laptop sends each file
no machine has yet once, and machines copy the rest from each other, so a run sends only what changed and the laptop
opens no port and needs no SSH. Agents write only the changed files into their worktrees, so builds stay
incremental. TRX files come back from the same stores. A machine that lacks a repository's NuGet packages or a
required Playwright browser copies them from a peer that has them before it goes to the internet (in the sandbox, a new
agent got NEXT's 3.9 GB of packages from another agent instead of nuget.org), and so it does with the Docker images the
repository's Testcontainers and Aspire containers use. Agents install a required Playwright browser
themselves, without root. events.jsonl and `flock ui` work as in SSH mode. Membership and run state live in Redis; every
connection is mutual TLS with a CA that the first `add-machine --store` (or `flock fleet init`) creates. The owner's
setup, as one copy-paste block: docs/fleet.md, "What's left". Design, decisions and measured scenarios:
[docs/fleet.md](docs/fleet.md). SSH mode (`hosts.json`) is unchanged.

```sh
flock fleet add-machine server --ssh stefan@server --store --repo ~/src/NEXT
                                                  # the first machine: sets the fleet up (CA, this machine's cert and
                                                  # fleet.json, Redis on server), then server as an agent
flock fleet add-machine desktop --ssh stefan@192.168.178.71 --transient --repo ~/src/NEXT
                                                  # a machine over SSH: cert, flock, .NET (also what the repo needs),
                                                  # agent unit, no root; prints the root steps, also as one ssh -t line
flock fleet doctor                                # every machine checked, read-only, with the exact fixes
flock fleet init --store-ssh stefan@server        # (or the fleet alone first: CA, cert + fleet.json, Redis)
flock fleet update [desktop]                      # every machine add-machine set up (machines.json) to this flock build;
                                                  # flock test does it by itself for online agents on another build
flock fleet init                                  # (manual way) the fleet's CA only, in ~/.config/flock/fleet-ca
flock fleet cert desktop --san 192.168.178.71     # (manual way) a machine's certificate; copy the directory to it
flock agent                                       # on each machine (~/.config/flock/fleet.json, samples/fleet.json)
flock fleet install-agent --start                 # or: run it as a systemd user unit (no root; samples/flock-agent.service)
flock fleet status                                # machines, resources, warm environments, active runs
flock fleet drain desktop [--off]                 # finish current shards, take no new ones
flock fleet traffic [--seconds 30]                # what each machine sends and receives over the cluster
flock fleet wake [desktop]                        # Wake-on-LAN (MAC from add-machine); "wakeOnRun": true does it per run
flock test [--fleet] [--host a,b] [--agent-wait 120]
```

A simulated fleet (Redis, three agents with different CPU and memory limits, a client) runs on one machine:
[sandbox/fleet/](sandbox/fleet/README.md).

## Warm test environment

A plan can name a test AppHost (`"environment": { "appHost": "src/tests/Tests.AppHost/Tests.AppHost.csproj" }`).
During host preparation, alongside the test build, flock reuses that host's running AppHost if it was built from the
same AppHost sources (the envKey) and says it is ready; otherwise it builds and starts it, detached, and waits for
the AppHost to write `FLOCK_ENV_FILE`. Every shard then gets the file's variables (connection strings) plus
`FLOCK_SHARD_ID`, so fixtures can use the warm Postgres or Neo4j in a namespace of their own instead of starting
containers. If the environment does not come up on a host, that host runs its shards without it. The AppHost stays
up after the run. Each environment gets its own dashboard port (18888 for a host's first, then the next free ones),
so several repos can stay warm on one host; `flock env status` prints the URLs, and the live view shows a warm /
starting / failed badge per host that links to the dashboard. Contract and details: [docs/warm-env.md](docs/warm-env.md). Try it with
`samples/aspire-env/run.sh` (needs Docker), twice: the second run reuses the environment.
`FLOCK_SAMPLE_NAME=Other samples/aspire-env/run.sh` runs a copy as a second repository next to it.

## What happens on a host

```
~/.flock/<repoName>/mirror.git      SSH mode: bare mirror; each run pushes refs/flock/<runId>
~/.flock/<repoName>/wt-0, wt-1      worktree pool, each guarded by wt-N.lock (flock -n); a fleet agent writes it from
                                    its content store and records what it wrote in wt-N.state
~/.flock/store/                     fleet agents: content store, one file per blob (git blob id), shared by repos
~/.flock/<repoName>/env/<envKey>/   warm environment: AppHost build, env.json, apphost.pid, apphost.log
~/.flock/runs/<runId>/              per-run logs, pidfiles, generated runsettings, TRX
```

- The worktree lock is held by a `bash` that blocks on its stdin for the whole run. It is released when the
  run ends, when the SSH connection drops, or when flock dies.
- Builds and shards run under `setsid` with a pidfile. Ctrl-C (or SIGTERM) and the 900 s shard timeout kill
  the whole process group (TERM, then KILL after 10 s); Testcontainers' Ryuk removes the containers.
- A failed or timed-out shard is retried once, on another host while one is available. When the failed attempt's
  TRX names its failed tests, the retry runs only those (`FullyQualifiedName=…`, in the runsettings like every
  filter). It reruns the whole shard when the attempt timed out or crashed (the TRX is missing or unreadable, lists
  no failure, or shows an aborted run: VSTest's "Test Run Aborted", xUnit v3's "[FATAL ERROR]"). All cases of a
  failed theory rerun, since they share one fully qualified name.
- Results are merged per test over the attempts: a test that failed and then passed on retry counts as passed and
  is listed as flaky (the table's `FLAKY` column and "Flaky tests" list, `flaky` and `flakyTests` in summary.json,
  a dashed outline in the UI). A partial retry that exits 0 without running all of its tests (the filter matched
  nothing) does not pass the shard.
- A host that becomes unreachable mid-run (SSH fails before the job reports) leaves the run. Its shards go back to
  the queue for the other hosts without using up their retry; flock still tries to kill the job on it in the
  background before exiting. Detecting a silent drop takes about a minute (SSH keep-alive: 4 x 15 s).
- The hidden ref is deleted and the lock released in a `finally` block, also on cancel. A second Ctrl-C exits
  at once without that cleanup.

## Known limits

Found or confirmed in the sandbox (below):

- A host that stops answering is noticed after about 60 to 75 s (SSH keep-alive plus the kill attempt).
- A retry waits for a different host while one is in the run, even if that host is busy or about to be lost.
- On a lost host, the job may keep running until it ends on its own, and `refs/flock/<runId>` stays behind in its
  mirror; nothing prunes old refs or `~/.flock/runs/` yet. The worktree lock frees once that host's sshd notices the
  dropped connection.
- Changing the AppHost (a new envKey) removes the old environment's containers and volumes on the next run, because
  Aspire would otherwise keep an existing persistent container with its old settings; that run starts cold.
- `dotnet build` leaves the C# compiler server (`VBCSCompiler`) running on each host; it exits by itself when idle.

## Development

```sh
dotnet build Flock.slnx
dotnet test --solution Flock.slnx   # xUnit v3 on Microsoft.Testing.Platform (see global.json); fleet tests in tests/Flock.Fleet.Tests
```

### Working on `flock ui`

`sandbox/ui/ui-fleet.sh` starts a three-agent fleet as local processes (Redis in one container) next to everything
else, with a demo repository that produces flaky and failing tests; `sandbox/ui/shots.mjs` takes screenshots of every
page in both themes at laptop and phone width ([docs/ui.md](docs/ui.md#working-on-it)).

### Sandbox: two SSH hosts on one machine

[`sandbox/`](sandbox/README.md) is an Aspire AppHost that starts two SSH hosts and a client as containers on a private
network, so the whole SSH path (probe, git push, locks, remote jobs, `scp`, kill, lost hosts) runs for real without
a second machine. It needs Docker and the Aspire CLI (or `dotnet run`).

```sh
dotnet publish src/Flock -c Release -o sandbox/.out/flock
aspire run --project sandbox/AppHost
sandbox/fl test --plan plan.json     # live view: http://localhost:5190
```
