# Run events

Every `flock test` run writes its progress to the state directory, whether or not `flock ui` is running, so runs
started by agents or scripts show up too:

```
~/.local/state/flock/runs/<runId>/      ($XDG_STATE_HOME/flock when set)
  events.jsonl                          one JSON object per line, appended as things happen
  meta.json                             runId, repo, repoName, commit, startedAt, finishedAt, state, pid
```

`meta.json` `state` is `running`, `passed`, `failed` or `cancelled`. A reader that finds `running` but no live
process with that `pid` reports the run as `interrupted` (flock was killed). TRX files stay in the repository under
`.flock/runs/<runId>/<host>/`; `shardFinished` events carry their absolute path. Each shard's TRX is fetched as soon
as that shard ends.

Each line is written in one `write` and flushed, so a reader sees complete lines plus at most one partly written
last line, which it should leave for the next read. Fields that do not apply to an event are left out. Every event has
`type` and `ts` (ISO 8601 with offset).

| `type` | Fields | When |
| --- | --- | --- |
| `runStarted` | `runId`, `repo` (path), `repoName`, `commit` (snapshot SHA), `planFile`, `resultsDir`, `hosts` [`name`, `ssh`, `slots`], `shards` [`id`, `project`, `estimatedSeconds`], `envKey` (when the plan has an environment) | after the snapshot |
| `hostJoined` | `host`, `slots`, `reason` (load, for SSH hosts) | the host takes part |
| `hostSkipped` | `host`, `reason` (`unreachable`, `busy (...)`) | the probe left it out |
| `hostDropped` | `host`, `reason` | preparing it failed (no free checkout for 15 min, push, checkout, build), or it became unreachable mid-run |
| `hostWaiting` | `host`, `reason` | all its checkouts of the repository are in use by other runs; it waits for one, up to 15 min |
| `buildStarted` | `host`, `project` | `dotnet build` of one project, or of all together (`project` is then a text such as `5 test projects`) |
| `buildFinished` | `host`, `project`, `durationSeconds` | |
| `buildFailed` | `host`, `project`, `durationSeconds`, `exitCode`, `error` (log tail) | when not all build together, one build per project follows; when none builds, `hostDropped` |
| `shardQueued` | `shard`, `attempt` | at the start (longest first) and for each retry |
| `shardStarted` | `shard`, `attempt`, `host`, `slot` (0-based) | |
| `shardFinished` | `shard`, `attempt`, `host`, `slot`, `outcome` (`passed`/`failed`/`cancelled`), `passed`, `failed`, `skipped`, `flaky`, `retriedTests`, `durationSeconds`, `exitCode`, `trx`, `error` (output tail when not passed) | counts are the shard's per-test results over its attempts so far (a test that passed on retry counts as passed) and are absent when this attempt left no TRX; `flaky` lists the display names of tests that failed in one attempt and passed in another; `retriedTests` (fully qualified names) is present when the attempt was a partial retry |
| `shardTimedOut` | same as `shardFinished`, `outcome` `timedOut` | the shard ran into its time limit ([usage.md](usage.md#how-a-run-is-planned)) |
| `shardFinished` with `outcome` `hostLost` | `shard`, `attempt`, `host`, `error` | the SSH connection failed mid-attempt; the shard is queued again without using up its retry |
| `shardRetried` | `shard`, `attempt` (the next one), `host` (where it failed or was lost), `retriedTests` | followed by `shardQueued`; `retriedTests` (fully qualified names) is present when the retry runs only the failed tests, absent when it reruns the whole shard |
| `envStarting` | `host`, `envKey` | the plan has an `environment` and no warm AppHost with this envKey is ready on the host ([warm-env.md](warm-env.md)) |
| `envPurged` | `host`, `envKey` (the new one), `previousEnvKeys` (whose AppHost was still running), `containers`, `volumes` (names removed) | the AppHost changed: flock stopped the old envKey's AppHost and removed its persistent containers and their volumes before starting the new one |
| `envReady` | `host`, `envKey`, `dashboardUrl`, `durationSeconds` (purge + build + start + ready wait) | the environment came up; shards get its variables |
| `envReused` | `host`, `envKey`, `dashboardUrl`, `uptimeSeconds` (of the AppHost), `durationSeconds` (of the check) | a warm AppHost with this envKey was ready |
| `envFailed` | `host`, `envKey`, `error`, `reason` (`check`, `start`, `envKey`), `durationSeconds` | the host runs its shards without the environment |
| `runFinished` | `outcome` (`passed`/`failed`/`cancelled`), `exitCode`, `durationSeconds`, `passed`, `failed`, `skipped` | always the last line |

Fleet mode ([fleet.md](fleet.md)) writes the same events, with these differences and additions. `runStarted` has
`mode: "fleet"` and an empty `hosts` list (machines join as the run goes). `hostJoined` `reason` names the agent's
flock build and silo; `hostDropped` also comes when Orleans declares a machine's silo dead or its agent restarts, and
`hostSkipped` when an agent refuses the run (another fleet protocol). Attempts lost with their machine, or handed back
by an agent that is stopping, are `shardFinished` with `outcome` `hostLost`. Timestamps of shard events are when the
client recorded them; build and environment events carry the agent's clock.

| `type` | Fields | When |
| --- | --- | --- |
| `coordinatorActivated` | `host` (machine whose silo hosts the run grain), `reason` (`started`, `reactivated with its saved state`) | the run grain started, or came back on another silo after its own died |
| `codeTransferred` | `host`, `bytes` (what the machine got: from the client plus from peers), `peerBytes` (the peers' share), `durationSeconds`, `sources` [`from` (`client` or a peer's name), `bytes`] | the machine's content store has the run's snapshot (fleet protocol 5, [architecture.md](architecture.md#code-packages-and-images)) |
| `prepareStats` | `host`, `contentSeconds` (until its code was complete), `worktreeSeconds`, `filesWritten`, `bytes` (written into the worktree), `nugetBytes` (what restore downloaded), `nugetPeerBytes`, `nugetPeer`, `nugetPeerSeconds` (NuGet packages copied from a peer), `images` [`from` (a peer), `bytes` (as they travelled), `seconds`, `what` (the image)] | the machine is prepared for the run |
| `networkStats` | `host`, `sentBytes`, `receivedBytes`, `messages` | at the end of the run: what the machine's agent exchanged over the cluster while it was in the run |
| `toolsInstalled` | `host`, `reason`, `sources` [`from` (a peer), `bytes`, `seconds`, `what` (the browser folder)] | a machine installed required tools without root; `sources` lists the Playwright browsers it copied from peers |
| `machineStatus` | `host`, `cpus`, `cpuLoad` (0..1), `memoryTotalMb`, `memoryAvailableMb`, `slots`, `busySlots`, `version`, `online`, `tools`, `missingTools` (the required tools it has and lacks) | every 5 s for each machine in the run, from the fleet's live machine state |
| `runCancelled` | `reason` | the client was cancelled or gone, or no agent was left in the run |

## `flock ui` API

`flock ui [--port 5180] [--lan]` serves the web view ([ui.md](ui.md)) and a JSON API over the same files. It binds to
127.0.0.1 and refuses requests whose `Host` is not a loopback name; `--lan` binds to 0.0.0.0 and prints the LAN URLs
(anyone on the network can then read run results, failure messages and stack traces).

| Endpoint | Returns |
| --- | --- |
| `GET /api/runs` | `{active, recent}`: running runs and the 20 newest others, newest first, with shard counts |
| `GET /api/runs/{id}` | `{meta, events}`: the events so far |
| `GET /api/runs/{id}/stream` | Server-Sent Events: one message per line (`id` = line number), then `event: end` once the run finished or its process is gone. Resumes after `Last-Event-ID` or `?after=N`. |
| `GET /api/runs/{id}/shards/{shardId}/failures[?attempt=N]` | failed tests of the shard's latest (or given) attempt, with `message` and `stackTrace` from its TRX |

History, run-level failures, the fleet and the actions (start, stop, drain, doctor; loopback only): [ui.md](ui.md#api).
