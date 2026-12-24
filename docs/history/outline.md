# Outline: flock — distributed test shards across home machines

## Context

NEXT's integration tests (Cloud.Tests, ~3.3k tests) boot Postgres/Neo4j/MinIO/Redis via Testcontainers plus `WebApplicationFactory<API.Program>` — no Aspire involved. `.github/scripts/test-projects.py` already lists tests, splits them into class-level shards balanced by cached timings, and runs shards as parallel `dotnet test` processes on **one** machine (`:117-141`, `:218`). Whichever box an agent works on does all the work, while the desktop or laptop may sit idle.

## Scope

**In scope:**

- Standalone `flock` CLI (C# dotnet tool, new repo `~/Code/Personal/Flock`).
- Client-side work-stealing scheduler that runs a shard plan across `local` + SSH hosts (desktop .71, laptop .91).
- Shipping the working-tree snapshot (incl. uncommitted changes) to hosts over SSH.
- Collecting TRX results, merged summary, exit code, machine-readable output for agents.
- Small NEXT change: `test-projects.py --plan-only` emits the shard plan as JSON.

**Out of scope:**

- Coordinator/daemon, persistent queue, hosts joining mid-run.
- Kubernetes/k3s, renting Hetzner capacity on demand.
- Container reuse across shards (Testcontainers `WithReuse`) — measure first.
- Test-impact analysis ("only run affected tests").
- Running on GitHub CI; CI keeps using `test-projects.py` unchanged.

## Approach

**1. Plan (NEXT side).** `test-projects.py --plan-only [--out plan.json]` runs the existing discovery + sharding and writes, instead of executing:

```json
{ "repoName": "NEXT", "runsettings": "src/tests.runsettings",
  "shards": [ { "id": "cloud-03", "project": "src/tests/Cloud.Tests/Cloud.Tests.csproj",
                "filter": "(FullyQualifiedName~A)|(...)&Category!=FlakyIntegrationTest",
                "estimatedSeconds": 142 } ] }
```

Discovery needs a local build, which the developer has anyway. `flock` owns this schema (`docs/plan-schema.md` in Flock).

**2. Hosts config.** `~/.config/flock/hosts.json`: `[{ "name": "desktop", "ssh": "stefan@192.168.178.71", "slots": 2 }, { "name": "local", "slots": 1 }]`. `slots` = concurrent shards (each shard starts its own 4 containers, so keep it low).

**3. `flock doctor`.** Per host, in parallel: SSH reachable (ConnectTimeout 3 s), `git`, `dotnet --version` matches the client's major version, `docker info` OK. Prints a table.

**4. `flock test --plan plan.json [--json] [--host a,b]`:**

1. **Snapshot.** Build a commit of the working tree including untracked non-ignored files using a temp index (`GIT_INDEX_FILE=… git add -A; git write-tree; git commit-tree -p HEAD`). Doesn't touch the user's index or stash.
2. **Probe.** Hosts that are reachable and have `loadavg1 < 0.75 × nproc` join (`--include-busy` overrides). `local` always joins.
3. **Prepare (per host, in parallel).** Host layout: `~/.flock/<repoName>/mirror.git` (bare, created on first use) and a worktree pool `wt-0`, `wt-1`, each guarded by a lock file (`flock -n`). Then:
   - `git push ssh://host/~/.flock/<repo>/mirror.git <sha>:refs/flock/<runId>`.
   - Check out the free worktree detached at the SHA.
   - `dotnet build -c Release` once for each distinct project in the plan.

   Keeping the worktrees makes builds incremental. If no worktree is free, the host sits out the run. If a host fails to build, it is dropped and logged; the run fails only if every host fails.
4. **Schedule.** Shards go into one queue, ordered by `estimatedSeconds` descending. Each host runs `slots` worker loops; each loop takes the next shard as soon as it is free. A shard runs `dotnet test <proj> --no-build -c Release --filter <f> -s <runsettings> --logger "trx;LogFileName=<id>.trx" --results-directory ~/.flock/runs/<runId>` through a remote bash script sent on stdin (`ssh host bash -s`), with arguments base64-encoded, so nothing goes through shell quoting. Remote processes start under `setsid` with a pidfile.
5. **Failure handling.**
   - A failed or timed-out shard (900 s, as in CI) is retried once, on a different host where possible.
   - Ctrl-C or a timeout kills the remote process group through its pidfile.
   - Testcontainers' Ryuk removes the containers.
6. **Collect.** `scp` the TRX files to `.flock/runs/<runId>/<host>/`. Print a table (shard, host, duration, passed/failed) and the failed test names, then exit 0/1. `--json` writes the same as `summary.json` for agents. Also writes `class-timings.json` (`{fqClass: seconds}`) for the planner.
7. **Cleanup.** Delete `refs/flock/<runId>` and release the worktree locks (in a `finally` block, also on cancel).

**Code layout (Flock repo):** `src/Flock/` (System.CommandLine, CliWrap for processes), with `Snapshot`, `Hosts`, `Remote` (ssh/scp wrapper), `Scheduler` and `Results` (TRX parsing) as separate types. `tests/Flock.Tests/` (xUnit v3) covers the scheduler with a fake host executor, the plan parser, TRX parsing and the snapshot logic (temp git repo). Package as a dotnet tool, `flock`.

## Key Decisions

| Decision | Choice | Rationale |
| --- | --- | --- |
| Placement | Client-side work-stealing, no daemon | Zero infra; dynamic per-shard placement; owner's pick. |
| Transport | Temp-index snapshot commit pushed to a hidden ref in a per-host bare mirror | Covers uncommitted agent worktrees; no GitHub roundtrip; owner's pick. |
| Hosts | Agentless over SSH; only git, dotnet and docker on the host | Nothing to install or keep in sync on hosts. |
| Home | Standalone Flock repo; NEXT only gains `--plan-only` | Reusable; keeps the team-visible NEXT diff tiny. |
| Language | C# dotnet tool | Owner's pick; SDK already on every host. |
| Sharding | Reuse NEXT's planner via JSON | Timing-balanced class sharding already exists and is tested. |
| Build | Build on each host into reused worktrees | Shipping binaries is large and fragile; incremental builds amortise the cost. |
| Scheduling order | Longest estimated shard first | Cuts the tail of the run when hosts differ in speed. |
| Busy-host rule | Skip when loadavg1 ≥ 0.75 × nproc | Don't steal a machine someone is actively using; can be overridden. |
| Retry | Once, on another host | Mirrors CI's retry; separates flaky hosts from flaky tests. |
| Concurrent runs | Worktree pool of 2 per host, guarded by lock files | Two agents can test at once without clobbering each other. |

## Trade-offs

- Each host pays a build (incremental after the first run) plus container start-up per shard. That's worthwhile for multi-minute suites but slower than local for tiny runs. Plain `dotnet test` stays the fast path.
- Only hosts online when the run starts join; a desktop that boots mid-run doesn't help that run. Accepted in exchange for having no daemon.
- Timings in the plan come from whatever cache the planner has locally; until `class-timings.json` is fed back, the balance is rough.

## Execution profile

- **Tier:** in-session (top model, as an Orca worker)
- **Rationale:** greenfield, but the hard part is correctness under concurrency and failure: remote process lifecycles, cancellation, lock release, retries, quoting over SSH. Those call for judgment beyond what the outline spells out.
- **Escalation triggers:**
  - NEXT tests need secrets or env (user-secrets, `.env`) that aren't in git.
  - The timings cache format in `test-projects.py` isn't `class → seconds`.
  - Docker isn't available to the SSH user on a host.

## Open Questions

- Real speedup vs a local run — _needs a measured run: remote build time vs suite time on desktop/laptop._
- Feeding `class-timings.json` back into `test-projects.py` locally — _depends on the planner's existing timings format, which hasn't been read yet._
