# Outline: code and results over the Orleans cluster

## Context

Fleet runs move code with git today: the client `git push`es a snapshot commit over SSH into each agent's
`mirror.git` (or agents `git fetch` it from the client's `git http-backend`), the agent checks out `wt-N`, and TRX files
come back with scp (or an HTTPS PUT). Every machine and the client are already joined by the Orleans cluster over mutual
TLS, so code and results should travel there, as content-addressed deltas, between all machines rather than only from
the laptop.

## Scope

**In scope:**

- A content store per agent machine, reachable as a grain on that machine's silo.
- The client sends each missing file once into the fleet; agents copy the rest from each other.
- The agent builds `wt-N` from a manifest, writing only changed files.
- TRX results come back through the same store.
- Removed: `PushTransfer` (push/scp), `FleetServer` (git http-backend, TRX PUT), the client port and its firewall
  steps, `mirror.git`, `refs/flock/*`, git on agents, `"transfer"`, `--push`, `--client-port`. Fleet protocol 4 → 5.

**Out of scope:**

- SSH mode (hosts.json) keeps git push plus checkout.
- On the client, git still picks the files (respects `.gitignore`) and names the snapshot. AutoPlan, WarmEnv/EnvKey and
  runsettings keep reading from the snapshot commit. Nothing git leaves the laptop.
- `flock fleet add-machine`, `update` and `doctor` still use SSH: setup, not runs.

## Approach

**Manifest** (`src/Flock/Fleet/Content/Manifest.cs`):

- Built from `git ls-tree -r -l -z --full-tree <snapshot>`: one entry per file with path, mode
  (100644/100755/120000) and the blob id.
- Gitlinks (160000) are skipped; `git worktree add` doesn't fill submodules today either.
- **Content id = git blob id** (SHA-1 of `blob <len>\0<bytes>`). The client gets it for free from the stat-cached index;
  the agent checks it in C# without git.
- The manifest is serialized and stored as a blob of its own. `RunSpec` carries only its `ManifestId`, so the run
  grain's Redis state stays small.

**Store** (`ContentStore.cs`, on disk at `<FlockHome>/store/aa/<rest>`):

- Shared across repositories.
- A write goes to a temporary file, has its hash checked, then is renamed into place; a wrong hash is discarded.
- Garbage collection after each materialize keeps:
  - ids referenced by any `wt-N` manifest,
  - the 3 newest manifests,
  - TRX blobs not yet collected, kept for 1 day.

**Grain** (`IContentGrain`, keyed by machine name):

- **Placement:** a new placement filter `[OnMachine]` allows only the silo whose metadata `flock.machine` equals the
  key. This is the same mechanism as `PreferStableSilos`: `FleetConfig.cs:171` gains the key. If no such silo is up,
  placement fails and the call errors instead of landing elsewhere.
- **Calls** are plain request/response (no observers, no `IAsyncEnumerable`):
  - `Missing(ids) → ids`
  - `Put(id, offset, chunk, total)`
  - `Read(id, offset, max) → chunk`
  - `CopyFrom(peerMachine, ids) → bytes copied`
- **Chunks** are 1 MiB, Brotli at its fastest level when that makes them smaller, otherwise raw, with 4 in flight.

**Who sends what** (in `FleetRun`, replacing `PushToAsync`):

1. Client: snapshot → manifest → `Missing(...)` on each machine as it joins the run.
2. For each id a machine lacks:
   - if a peer has it, or is receiving it right now, the client tells the machine to `CopyFrom` that peer and the
     bytes go machine to machine;
   - otherwise the client `Put`s it to the machine that asked (as built: whichever machine joins first; no preference
     for stable machines).
3. A desktop that joins late takes everything from the server; the laptop uploads each new blob once per run, not once
   per machine.
4. Logs per machine:
   - `[desktop] 12 files, 3.4 MB from laptop, 331 MB from server in 9.1 s`;
   - `[desktop] up to date` when nothing was missing.
   - A `CodeTransferred` event with bytes per source.

**Agent prepare** (`Agent.cs` `FetchAsync` → `SyncAsync`):

- Waits until the manifest and all its blobs are in the local store. `PushWait` stays at 5 minutes, measured from the
  last time the store grew, as it is now.
- Then materializes the files.

**Materialize** (`Worktree.cs`, replacing `Remote.CheckoutAsync` for fleet agents):

- `wt-N/.flock/manifest` records `path → id, mode, size, mtime` from the last materialize.
- For each entry:
  - same id and unchanged size and mtime → untouched (the mtime is kept, so builds stay incremental);
  - otherwise the file on disk is hashed, and if it already matches, it is kept;
  - else it is written from the store (temporary file plus rename), with its mode set or as a symlink.
- Paths in the old manifest but not the new one are deleted, and directories left empty are removed.
- Files in neither manifest (bin/obj, files a test left behind) are left alone.
- **Migrating an old git `wt-N`:** delete its `.git` file. The first materialize finds matching hashes, so no rebuild
  follows. Remove `mirror.git` after that.

**Results:**

- The agent puts each TRX into its store, and `AttemptReport` carries the id and file name.
- The client `Read`s it from that machine's content grain into `.flock/runs/<run>/<machine>/`, then the agent's GC
  drops it.
- `IsResultPath` and its path checks go away: the only input is a hex id.

**Admission:** any online agent can join a run again; joining is no longer limited to machines.json. machines.json
stays for `update` and `doctor`.

## Key Decisions

| Decision | Choice | Rationale |
| --- | --- | --- |
| Transport | Orleans grain calls over the existing mTLS cluster | Already connected and authenticated; no SSH, port or git at run time |
| Content id | git blob id | Free on the client; the agent checks it with SHA-1, no git there |
| Delta unit | Whole files, deduplicated by id | NEXT's big files are binaries that rarely change (ffmpeg `.so`, `.onnx`); source files are small |
| Client calls only | Client `Put`s; machines `CopyFrom` peers | Works without observers returning values (not checked for Orleans 10); the client stays outbound-only |
| Distribution | Each blob leaves the laptop once; peers copy machine to machine | The laptop's Wi-Fi uplink is the slow link; the server and desktop share a LAN |
| Placement | `[OnMachine]` filter on silo metadata | Same pattern as `PreferStableSilos`; fails fast when the machine is down |
| Chunking | 1 MiB request/response, Brotli fastest if smaller, 4 in flight | Far below Orleans' message limits; restart at a chunk boundary |
| Results | Through the same store | One channel; scp and the TRX PUT go away |
| Old flags | `transfer`, `--push` and `--client-port` are ignored with a one-line note | Old fleet.json files keep working |
| Protocol | 5 | Agents on protocol 4 can't sync; `flock fleet update` already handles mismatched protocols before a run |
| SSH mode | Unchanged (git) | Hosts there run no flock; decided earlier |

## Trade-offs

- **Gain:** one channel and outbound-only runs. No git on agents, no mirror, no `refs/flock`, no port 7480, no scp. A
  late machine gets its code from a LAN peer instead of the laptop.
- **Accept:**
  - A changed large file is sent whole (no delta inside the file).
  - Our own store, garbage collection and materialize code to maintain.
  - Files a test leaves behind in `wt-N` stay until a manifest deletes that path; `git clean -fd` used to remove them.
- **Accept:** the first run after the update hashes every file in each existing `wt-N` once (about 336 MB for NEXT, a
  few seconds) to avoid a full rebuild.

## Execution profile

- **Tier:** in-session
- **Rationale:** the work cuts across many places:
  - the Orleans placement filter, a grain on a chosen silo, and the client's scheduling of chunks and peer copies;
  - concurrent writes to the store (two worktrees, two runs);
  - materialize correctness (mtimes, modes, symlinks, migration);
  - removing three transfer paths.
  Too much judgment for an executor.
- **Escalation triggers:** n/a, done in session. One commit per step, each with tests and a sandbox scenario:
  1. store and manifest;
  2. grain and placement;
  3. materialize;
  4. client scheduling and peer copy;
  5. results;
  6. removal of git, push and pull;
  7. docs.

## Open Questions

- Brotli versus raw for already-compressed binaries such as `.so` and `.mp4`: a test of "compress only when smaller"
  costs CPU on every chunk. _Measure on NEXT's tree in the sandbox; adjust the rule if Brotli at its fastest level costs
  more than the link saves._
