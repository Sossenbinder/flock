# flock: warm Aspire environment per host

## Goal

Today every shard starts its own Postgres, Neo4j, MinIO and Redis containers through Testcontainers. Neo4j and Postgres are slow to start. Instead, each host keeps one Aspire-managed environment warm across shards and runs, and each shard gets an isolated slice of it.

## Contract between flock and the repo under test

1. **Plan.** An optional top-level field `"environment": { "appHost": "<repo-relative .csproj>", "readyTimeoutSeconds": 180 }`.
2. **Environment file.** The repo's test AppHost writes JSON to the path in env var `FLOCK_ENV_FILE` once all of its resources are healthy:
   `{ "ready": true, "variables": { "<NAME>": "<value>", ... } }`
   Variables are generic name → value pairs, e.g. connection strings. flock doesn't interpret them.
3. **Fleet agents** ([fleet.md](fleet.md)) also export `FLOCK_AGENT=<machine name>` to the AppHost and to every
   shard. An AppHost that gives its containers fixed names should add it to them when several agents can share one
   Docker daemon (the fleet sandbox runs three agents on one), or they would share and purge each other's containers;
   `samples/aspire-env` does.
4. **Shard process.** flock passes every variable from the environment file to each shard's `dotnet test`, plus `FLOCK_SHARD_ID`: lowercase `[a-z0-9]`, starts with a letter, at most 30 characters, unique per shard attempt.
5. **Repo side.** When `FLOCK_SHARD_ID` and the variables the fixtures need are both set, fixtures use the warm services and create their own isolated namespace instead of starting containers:
   - Postgres: a database `s_<FLOCK_SHARD_ID>` (one per process-wide fixture; a fixture per test class needs a
     suffix of its own, because one shard can hold several classes and their fixtures start in parallel)
   - Neo4j: a database `s<FLOCK_SHARD_ID>` (needs Neo4j Enterprise; use the `-enterprise` tag of the version the tests use today, with the eval licence)

   Each fixture drops its namespace when it is disposed. When the variables are absent, behaviour is exactly as today. Redis and MinIO keep their per-shard Testcontainers (they start fast); out of scope here.

## flock side

- **Env identity.** `envKey` = hash of the git tree of the AppHost project's directory, plus `Directory.Build.props`, `Directory.Packages.props` and `global.json` if present, all at the run's snapshot.
- **Env layout** on each host: `~/.flock/<repo>/env/<envKey>/`, holding the build output, `env.json`, `apphost.pid` and `apphost.log`.
- **`flock test` with `environment` in the plan:** during host preparation, in parallel with the test build:
  - If an AppHost with the same envKey is alive and its `env.json` says ready, reuse it.
  - Otherwise stop any older AppHost for that repo, build the AppHost from the snapshot worktree into the env directory (so later checkouts of the worktree can't break it), and start it detached (setsid plus pidfile) with `FLOCK_ENV_FILE` set. Wait for `ready` up to the timeout.
  - Containers use `ContainerLifetime.Persistent`, so they survive an AppHost restart.
  - **When the envKey changed** (the AppHost was edited), flock also purges the old AppHost's persistent containers and their volumes before starting the new one, as `flock env down --purge` would, and emits `envPurged`. Otherwise a stale container would survive silently: Aspire keeps an existing persistent container even when the AppHost now configures it differently. Losing the warm state on such a change is fine; it is rare.
- **Fallback.** If the environment fails to come up on a host, that host still runs shards, just without the environment variables. It logs a warning event. The run doesn't fail because of it.
- **The AppHost outlives the run.** It is NOT stopped when the run ends; staying warm is the point.
- **`flock env status [--host]`** shows, per host, the repo, envKey, whether the AppHost is alive and ready, its uptime and its dashboard URL. **`flock env down [--host] [--purge]`** stops the AppHost; `--purge` also removes its persistent containers and volumes. Both take `--repo <repoName>` to act on one project's environment only (default: every repo on the host), so tearing one down leaves the others warm.
- **Events and UI.** New events `envReused`, `envStarting`, `envPurged`, `envReady`, `envFailed`, camelCase like flock's other events (an earlier draft of this design named them `env_reused` and so on). In the UI, each host lane shows a small badge: warm, starting, failed, or none, plus "old env purged" when `envPurged` happened.
- **Dashboard.** Each environment's AppHost dashboard runs on its own port (anonymous access, bound to the host's LAN address), so several repos can keep an environment warm on one host at once. flock picks free ports when the environment starts, records them in `~/.flock/<repo>/env/<envKey>/ports.json` and reuses them on restart while they are still free. `flock env status` prints each environment's dashboard URL and the UI host badge links to it. (An earlier draft fixed the port at 18888 per host.)

## NEXT side

- A new project `src/tests/Leagues.Tests.AppHost` (Aspire 13.4.6, same as `src/AppHost`), containing only:
  - Postgres with the test image and `max_connections=2000`
  - Neo4j Enterprise with the same major version as the tests and the eval licence

  Both use `ContainerLifetime.Persistent` with fixed container names `flock-next-postgres` and `flock-next-neo4j`. When everything is healthy, it writes the environment file with the connection variables. It doesn't seed any data.
- Postgres and Neo4j fixtures in Cloud.Tests and Leagues.Module.Profiles.Tests (including Respawn in `ProfilesTestFixture`) get the external mode described above.
- `test-projects.py --plan-only` gains `--environment <appHost csproj>`, which adds the `environment` field to the plan.

## flock implementation notes

What the flock side does where the design above leaves a detail to the implementation. Code:
`src/Flock/WarmEnv.cs`, `src/Flock/EnvCommand.cs`; sample: `samples/aspire-env/`.

- **envKey.** 16 hex characters of a SHA-256 over: the `appHost` path, the git tree hash of its directory, and the
  blob hash of every `Directory.Build.props`, `Directory.Packages.props` and `global.json` in that directory and each
  parent up to the repository root (MSBuild and the SDK pick these up from any parent). It is computed once per run on
  the snapshot commit, so uncommitted changes count. If `appHost` is not in the snapshot, every host logs
  `envFailed` and the run goes on without the environment.
- **Layout.** Besides `bin/`, `env.json`, `apphost.pid`, `apphost.log` and `ports.json` in `~/.flock/<repo>/env/<envKey>/`,
  `~/.flock/<repo>/env/` holds `.lock` (one run at a time checks, builds or starts a host's environment; another
  run waits for it, then reuses what it started) and `containers` (one `<envKey> <container id>` line per persistent
  container flock's AppHosts created; see `--purge`).
- **Changed AppHost.** Starting an environment stops all of the repo's AppHosts on the host, deletes the other envKeys'
  directories, and removes every recorded container of another envKey plus the volumes mounted into it. This also
  covers a previous envKey whose directory is already gone (a run whose new AppHost then failed to build). If a
  recorded container cannot be removed (Docker missing, `docker rm` fails), the environment fails on that host
  (`envFailed`) rather than start next to a stale container. A restart with the same envKey (AppHost died or was
  not ready) keeps the containers.
- **Reuse check.** The pid in `apphost.pid` is alive, its command line contains `<envDir>/bin/`, and `env.json`
  parses with `"ready": true`. Anything else stops the AppHost (if running) and starts a fresh one.
- **Build.** `dotnet build <appHost> -c Release -o ~/.flock/<repo>/env/<envKey>/bin` in the run's worktree, in
  parallel with the test build. Shards on a host start once both are done (or the environment has failed).
- **Start.** `setsid` makes the AppHost a session leader; it runs `dotnet <envDir>/bin/<AppHost>.dll` with
  `FLOCK_ENV_FILE`, `DOTNET_ENVIRONMENT=Development`, `ASPNETCORE_URLS=http://<LAN address>:<dashboard>`,
  `ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL=http://localhost:<otlp>`, `ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL=http://localhost:<resourceService>`,
  `ASPIRE_ALLOW_UNSECURED_TRANSPORT=true` and `ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true`. The LAN address is
  the source address of the host's default route (`ip -4 route get`), else the first of `hostname -I`, else
  127.0.0.1.
- **Ports.** `ports.json` is `{"dashboard":18888,"otlp":18889,"resourceService":18890}`. Before each start flock
  reads the host's listening TCP ports (`/proc/net/tcp`, `/proc/net/tcp6`) and every other environment's
  `ports.json` (all repos). Each port of this environment's previous `ports.json` is kept while it is in neither set,
  so a restarted AppHost keeps its dashboard URL; any other port is the lowest free one from 18888 up (to 19887). A
  host's first environment therefore gets 18888-18890, a second one 18891-18893. The start script re-checks the
  other environments' `ports.json` and writes its own under a host-wide lock (`~/.flock/.env-ports.lock`) and picks
  again if another repo took a port meanwhile. Ports of a stopped environment stay reserved until its directory goes
  (a new envKey deletes the old one). A new envKey starts with no `ports.json`, but usually gets the same ports
  back, as the old directory's were freed just before.
- **Several repos on one host.** Each repo has its own env directory, lock, ports and containers record. Their
  AppHosts must not use the same container names (Aspire would share a fixed-name persistent container between
  them, and purging one would break the other), so give each repo's test AppHost its own names.
- **Ready wait.** flock looks at `env.json` once a second. It gives up when the AppHost exits or after
  `readyTimeoutSeconds`, with the end of `apphost.log` in the `envFailed` event. An AppHost that timed out is left
  running (a slow first image pull can still finish); the next run restarts it unless it is ready by then.
- **Shards.** Every shard attempt gets `FLOCK_SHARD_ID`, with or without the environment: `f` + 10 base-36 characters
  of a hash of the run id + the shard's index in the plan + `a` + the attempt, e.g. `fk3x09qzb1m4a1`. The
  environment's variables are exported to the shard's `dotnet test` only when the environment is up on that host.
  `env.json` may not set `FLOCK_SHARD_ID`.
- **`--purge`.** Aspire's DCP runs inside the AppHost's session and labels each container with the pid that created it
  (`com.microsoft.developer.usvc-dev.creatorProcessId`). After each `envReady`, flock appends to
  `~/.flock/<repo>/env/containers`, under the new envKey, every container labelled `com.microsoft.developer.usvc-dev.persistent=true`
  whose creator is in that session. `flock env down --purge` stops the AppHosts, then removes those containers and
  the volumes mounted into them. Containers flock did not record (started by a dev AppHost, say) are left alone.
- **Persistent containers keep their settings.** Seen with Aspire 13.4.6: changing a container's arguments in the
  AppHost (`max_connections`) gives a new envKey and a restarted AppHost, but Aspire keeps using the existing
  persistent container with the old arguments. This is why a changed envKey purges the old containers (above).
- **Events** (camelCase, like the rest of [events.md](events.md)): `envStarting` (`host`, `envKey`), `envPurged`
  (`host`, `envKey` (the new one), `previousEnvKeys` whose AppHost was still running, `containers` and `volumes`
  removed; only when one of these is not empty), `envReady` (`host`, `envKey`, `dashboardUrl`, `durationSeconds`: purge plus build plus start
  plus ready wait), `envReused` (`host`, `envKey`, `dashboardUrl`, `uptimeSeconds`, `durationSeconds` of the check),
  `envFailed` (`host`, `envKey`, `error`, `reason`: `check`, `start` or `envKey`).
