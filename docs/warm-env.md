# Warm test environment

flock can keep one Aspire AppHost running on each machine, so shards share its databases instead of each starting its own.
Heavy containers (Postgres, Neo4j) then start once per machine and stay up across shards and runs; each shard uses a database
of its own in them.

Worth it for resources that start slowly. For small ones, or tests that change server state, let the tests start their own
([samples/aspire-testing](../samples/aspire-testing/README.md) compares the two). It works on the [fleet](fleet.md), on [SSH
hosts](ssh-hosts.md) and on this machine; every machine needs Docker.

## Turn it on

Three things in your repository. [samples/aspire-env](../samples/aspire-env) has all of them; run it with
`samples/aspire-env/run.sh` twice, and the second run reuses the environment.

**1. Name the AppHost** in `.flock.json` (or in a plan, [plan-schema.md](plan-schema.md)):

```json
{ "environment": { "appHost": "src/tests/Tests.AppHost/Tests.AppHost.csproj", "readyTimeoutSeconds": 180 } }
```

A small AppHost made for the tests, with `ContainerLifetime.Persistent` containers, a fixed password (a persistent container
keeps the one it was created with) and, where several agents share one Docker daemon, `FLOCK_AGENT` in the container name.

**2. The AppHost says when it is ready.** flock starts it with `FLOCK_ENV_FILE` set to a path. Once every resource is
healthy, it writes this there (to a temporary file first, then renamed):

```json
{ "ready": true, "variables": { "ConnectionStrings__postgres": "Host=…" } }
```

flock does not interpret the variables; it sets them for every shard's `dotnet test`.

**3. The fixtures use them.** Every shard also gets `FLOCK_SHARD_ID`: lower-case letters and digits, starting with a letter,
at most 30 characters, different for every attempt. When it and the connection string are set, a fixture creates a database
of its own and drops it at the end; when they are not, it starts a container as it always did:

- Postgres: a database `s_<FLOCK_SHARD_ID>`. A fixture per test class adds a suffix of its own, because one shard can hold
  several classes whose fixtures start in parallel.
- Neo4j: a database `s<FLOCK_SHARD_ID>`, which needs the Enterprise edition.

## What happens in a run

While a machine builds the tests, flock looks for a running AppHost that was built from the same AppHost sources and says it
is ready, and uses it. Otherwise it builds the AppHost, starts it detached, and waits for the file.

- **You changed the AppHost:** the old one is stopped and its persistent containers and their volumes are removed before the
  new one starts. Aspire would otherwise keep a container with the old settings.
- **It does not come up:** the machine runs its shards without it, with a warning.
- **After the run** it stays up. That is the point.

```sh
flock env status                       # per machine: repository, running or not, ready, uptime, dashboard
flock env down [--host a,b] [--repo X] # stop it; --purge also removes its persistent containers and volumes
```

`flock ui` shows a badge per machine (warm, starting, failed) that links to the environment's Aspire dashboard. Each
environment has a dashboard port of its own, from 18888 up, on the machine's LAN address. The dashboard asks for a token,
which is part of the link; `flock env status` prints the link too.

When it fails, the reason is in the run's output and in `~/.flock/<repo>/env/<envKey>/apphost.log` on that machine.

## Details

Code: `src/Flock/WarmEnv.cs`, `src/Flock/EnvCommand.cs`.

- **envKey.** 16 hex characters of a SHA-256 over: the `appHost` path, the git tree hash of its directory, and the blob hash
  of every `Directory.Build.props`, `Directory.Packages.props` and `global.json` in that directory and each parent up to the
  repository root (MSBuild and the SDK pick these up from any parent). It is computed once per run on the snapshot commit, so
  uncommitted changes count. If `appHost` is not in the snapshot, every host logs `envFailed` and the run goes on without the
  environment.
- **Layout.** Besides `bin/`, `env.json`, `apphost.pid`, `apphost.log` and `ports.json` in `~/.flock/<repo>/env/<envKey>/`,
  `~/.flock/<repo>/env/` holds `.lock` (one run at a time checks, builds or starts a host's environment; another run waits
  for it, then reuses what it started) and `containers` (one `<envKey> <container id>` line per persistent container flock's
  AppHosts created; see `--purge`).
- **Changed AppHost.** Starting an environment stops all of the repo's AppHosts on the host, deletes the other envKeys'
  directories, and removes every recorded container of another envKey plus the volumes mounted into it. This also covers a
  previous envKey whose directory is already gone (a run whose new AppHost then failed to build). If a recorded container
  cannot be removed (Docker missing, `docker rm` fails), the environment fails on that host (`envFailed`) rather than start
  next to a stale container. A restart with the same envKey (AppHost died or was not ready) keeps the containers.
- **Reuse check.** The pid in `apphost.pid` is alive, its command line contains `<envDir>/bin/`, and `env.json` parses with
  `"ready": true`. Anything else stops the AppHost (if running) and starts a fresh one.
- **Build.** `dotnet build <appHost> -c Release -o ~/.flock/<repo>/env/<envKey>/bin` in the run's worktree, in parallel with
  the test build. Shards on a host start once both are done (or the environment has failed).
- **Start.** `setsid` makes the AppHost a session leader; it runs `dotnet <envDir>/bin/<AppHost>.dll` with `FLOCK_ENV_FILE`,
  `DOTNET_ENVIRONMENT=Development`, `ASPNETCORE_URLS=http://<LAN address>:<dashboard>`,
  `ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL=http://localhost:<otlp>`,
  `ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL=http://localhost:<resourceService>`, `ASPIRE_ALLOW_UNSECURED_TRANSPORT=true` and a
  random `ASPIRE_DASHBOARD_FRONTEND_BROWSERTOKEN`. The LAN address is the source address of the host's default route (`ip -4
  route get`), else the first of `hostname -I`, else 127.0.0.1.
- **Ports.** `ports.json` is `{"dashboard":18888,"otlp":18889,"resourceService":18890}`. Before each start flock reads the
  host's listening TCP ports (`/proc/net/tcp`, `/proc/net/tcp6`) and every other environment's `ports.json` (all repos). Each
  port of this environment's previous `ports.json` is kept while it is in neither set, so a restarted AppHost keeps its
  dashboard URL; any other port is the lowest free one from 18888 up (to 19887). A host's first environment therefore gets
  18888-18890, a second one 18891-18893. The start script re-checks the other environments' `ports.json` and writes its own
  under a host-wide lock (`~/.flock/.env-ports.lock`) and picks again if another repo took a port meanwhile. Ports of a
  stopped environment stay reserved until its directory goes (a new envKey deletes the old one). A new envKey starts with no
  `ports.json`, but usually gets the same ports back, as the old directory's were freed just before.
- **Several repos on one host.** Each repo has its own env directory, lock, ports and containers record. Their AppHosts must
  not use the same container names (Aspire would share a fixed-name persistent container between them, and purging one would
  break the other), so give each repo's test AppHost its own names.
- **Ready wait.** flock looks at `env.json` once a second. It gives up when the AppHost exits or after `readyTimeoutSeconds`,
  with the end of `apphost.log` in the `envFailed` event. An AppHost that timed out is left running (a slow first image pull
  can still finish); the next run restarts it unless it is ready by then.
- **Shards.** Every shard attempt gets `FLOCK_SHARD_ID`, with or without the environment: `f` + 10 base-36 characters of a
  hash of the run id + the shard's index in the plan + `a` + the attempt, e.g. `fk3x09qzb1m4a1`. The environment's variables
  are exported to the shard's `dotnet test` only when the environment is up on that host. `env.json` may not set
  `FLOCK_SHARD_ID`.
- **`--purge`.** Aspire labels each container with the pid that created it
  (`com.microsoft.developer.usvc-dev.creatorProcessId`). After each `envReady`, flock appends to
  `~/.flock/<repo>/env/containers`, under the new envKey, every container labelled
  `com.microsoft.developer.usvc-dev.persistent=true` whose creator belongs to that AppHost. Up to Aspire 13.4 the creator ran
  in the AppHost's session; since 13.6 it is `dcp run-controllers`, a child of `dcp start-apiserver --monitor <AppHost pid>`,
  so flock looks at the creator's parents for either. `flock env down --purge` stops the AppHosts, then removes those
  containers and the volumes mounted into them. Containers flock did not record (started by a dev AppHost, say) are left
  alone.
- **Persistent containers keep their settings.** Seen with Aspire 13.4.6: changing a container's arguments in the AppHost
  (`max_connections`) gives a new envKey and a restarted AppHost, but Aspire keeps using the existing persistent container
  with the old arguments. This is why a changed envKey purges the old containers (above).
- **Events** ([events.md](events.md)): `envStarting` (`host`, `envKey`), `envPurged` (`host`, `envKey` (the new one),
  `previousEnvKeys` whose AppHost was still running, `containers` and `volumes` removed; only when one of these is not
  empty), `envReady` (`host`, `envKey`, `dashboardUrl`, `durationSeconds`: purge plus build plus start plus ready wait),
  `envReused` (`host`, `envKey`, `dashboardUrl`, `uptimeSeconds`, `durationSeconds` of the check), `envFailed` (`host`,
  `envKey`, `error`, `reason`: `check`, `start` or `envKey`).
