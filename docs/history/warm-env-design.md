# flock: warm Aspire environment per host (the original design)

History. How it works today: [../warm-env.md](../warm-env.md).

## Goal

Today every shard starts its own Postgres, Neo4j, MinIO and Redis containers through Testcontainers. Neo4j and Postgres are slow to start. Instead, each host keeps one Aspire-managed environment warm across shards and runs, and each shard gets an isolated slice of it.

## Contract between flock and the repo under test

1. **Plan.** An optional top-level field `"environment": { "appHost": "<repo-relative .csproj>", "readyTimeoutSeconds": 180 }`.
2. **Environment file.** The repo's test AppHost writes JSON to the path in env var `FLOCK_ENV_FILE` once all of its resources are healthy:
   `{ "ready": true, "variables": { "<NAME>": "<value>", ... } }`
   Variables are generic name → value pairs, e.g. connection strings. flock doesn't interpret them.
3. **Fleet agents** ([fleet.md](../fleet.md)) also export `FLOCK_AGENT=<machine name>` to the AppHost and to every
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
