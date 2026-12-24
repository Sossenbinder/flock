# SSH hosts

The simpler way to use other machines: a list of hosts, reached over SSH by the `flock test` that runs. No service runs on
them between runs, only a [warm environment](warm-env.md) if the repository has one. Compared with the [fleet](fleet.md): no
agent, store or certificates to set up, but a host cannot join or leave during a run, every host gets the code from your
machine, and flock has to reach each one over SSH for the whole run.

`flock test` uses these hosts when no fleet agent is online, or with `--ssh`.

## hosts.json

`~/.config/flock/hosts.json` (start from [samples/hosts.json](../samples/hosts.json)):

```json
[
  { "name": "desktop", "ssh": "me@desktop", "slots": 2 },
  { "name": "laptop", "ssh": "me@laptop", "slots": 1, "dotnet": "~/.dotnet/dotnet" },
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
  The tool shares its name with util-linux's `flock`; the host scripts always call the system one (`command -p flock`), so
  installing the tool on a host is safe.

`--hosts-file <path>` uses another config.

## Setting up a host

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

`flock doctor` checks SSH, git, the .NET SDKs and Docker on every host.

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

- A host that stops answering is noticed after about 60 to 75 s (SSH keep-alive plus the kill attempt).
- A retry waits for a different host while one is in the run, even if that host is busy or about to be lost.
- On a lost host, the job may keep running until it ends on its own, and `refs/flock/<runId>` stays behind in its
  mirror; nothing prunes old refs or `~/.flock/runs/` yet. The worktree lock frees once that host's sshd notices the
  dropped connection.
- Changing the AppHost (a new envKey) removes the old environment's containers and volumes on the next run, because
  Aspire would otherwise keep an existing persistent container with its old settings; that run starts cold.
- `dotnet build` leaves the C# compiler server (`VBCSCompiler`) running on each host; it exits by itself when idle.
