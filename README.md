# Flock

Run a .NET test shard plan across your own machines over SSH. `flock test` snapshots your working tree (uncommitted
changes included), pushes it with git to every host, builds there, hands shards out from one queue, longest first, and
brings back one result table, the TRX files and per-class timings for the next plan. `flock ui` shows the run live.

- Design: [docs/outline.md](docs/outline.md)
- Plan format: [docs/plan-schema.md](docs/plan-schema.md)
- Run events and the UI's API: [docs/events.md](docs/events.md)

## Install

Needs the .NET 10 SDK (or runtime plus ASP.NET Core runtime 10 for the installed tool).

```sh
V=0.1.0-dev.$(date +%Y%m%d%H%M%S)   # a new version per build: the same version again would keep the old build
dotnet pack src/Flock -c Release -p:Version=$V
dotnet tool update --global --add-source artifacts/nupkg --version $V --allow-downgrade Flock.Cli   # installs or updates; command: flock
```

`dotnet tool update` without a new version reports "already installed" and keeps the build it has (and NuGet's
cache holds the old package under the same version), so every build gets its own.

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
flock hosts setup --plan plan.json [--host desktop]   # run inside the repository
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
flock hosts setup [--plan p.json] # install .NET into ~/.dotnet on each host, print what needs root
                  [--host desktop]
flock test --plan plan.json       # run the plan; exit 0 if every shard passed, 1 otherwise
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
flock ui                          # live run view at http://localhost:5180
         [--port 5180]
         [--lan]                  # listen on 0.0.0.0 and print the LAN URLs
```

Exit codes: 0 passed, 1 failed, 2 usage or config error, 130 cancelled.

Run `flock test` inside the repository. It snapshots the working tree (uncommitted and untracked files
included, ignored files excluded) without touching your index, HEAD or stash, and writes results to
`.flock/runs/<runId>/` (`<host>/*.trx`, `class-timings.json`, `summary.json` with `--json`). `.flock/` ignores
itself.

## Live run view

`flock test` records every state change in `~/.local/state/flock/runs/<runId>/events.jsonl`, for every run, and prints
the run's URL (`http://localhost:5180/runs/<runId>`) when it starts. `flock ui` serves that view from the same files;
start it before, during or after a run, the run itself never depends on it. The page lists active and recent runs
and shows the selected one live: one lane per host with its builds and shard attempts in time order, and the failed
tests (message and stack trace) of a failed shard on click. Event format and API: [docs/events.md](docs/events.md).

## Fleet mode (Orleans)

Instead of SSH, every machine can run `flock agent`: an Orleans silo that publishes the machine's live resources
(CPUs, load, free memory, slots, docker, dotnet, warm environments) and pulls shards while it has capacity, so
machines can join and leave mid-run and a run survives a machine dying mid-shard. `flock test --fleet` connects as an
Orleans client, serves the snapshot to the agents over git's smart HTTP (only missing objects travel) and receives
their TRX files; events.jsonl and `flock ui` work as in SSH mode. Membership and run state live in Redis; every
connection is mutual TLS with a CA that `flock fleet init` creates. Design, decisions and measured scenarios:
[docs/fleet.md](docs/fleet.md). SSH mode (`hosts.json`) is unchanged.

```sh
flock fleet init --advertise 192.168.178.91 --store-ssh stefan@server   # CA, this machine's cert + fleet.json, Redis on the server
flock fleet add-machine desktop --ssh stefan@192.168.178.71 --transient  # a machine over SSH: cert, flock, .NET, agent unit (no root)
flock fleet init                                  # (manual way) the fleet's CA only, in ~/.config/flock/fleet-ca
flock fleet cert desktop --san 192.168.178.71     # (manual way) a machine's certificate; copy the directory to it
flock agent                                       # on each machine (~/.config/flock/fleet.json, samples/fleet.json)
flock fleet install-agent --start                 # or: run it as a systemd user unit (no root; samples/flock-agent.service)
flock fleet status                                # machines, resources, warm environments, active runs
flock fleet drain desktop [--off]                 # finish current shards, take no new ones
flock test --plan plan.json --fleet [--host a,b] [--agent-wait 120]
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
~/.flock/<repoName>/mirror.git      bare mirror; each run pushes refs/flock/<runId>
~/.flock/<repoName>/wt-0, wt-1      worktree pool, each guarded by wt-N.lock (flock -n)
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

### Sandbox: two SSH hosts on one machine

[`sandbox/`](sandbox/README.md) is an Aspire AppHost that starts two SSH hosts and a client as containers on a private
network, so the whole SSH path (probe, git push, locks, remote jobs, `scp`, kill, lost hosts) runs for real without
a second machine. It needs Docker and the Aspire CLI (or `dotnet run`).

```sh
dotnet publish src/Flock -c Release -o sandbox/.out/flock
aspire run --project sandbox/AppHost
sandbox/fl test --plan plan.json     # live view: http://localhost:5190
```
