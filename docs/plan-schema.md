# Shard plan schema

`flock test` makes this plan itself from the repository's test projects, its `.flock.json` and earlier runs' timings
(README, "`flock test` with nothing else"; `flock plan` prints it). `flock test --plan <file>` runs one made elsewhere,
e.g. by NEXT's `.github/scripts/test-projects.py --plan-only [--out plan.json]`; flock owns the format.
Example: [`samples/plan.json`](../samples/plan.json).

```json
{
  "repoName": "NEXT",
  "runsettings": "src/tests.runsettings",
  "shards": [
    {
      "id": "Cloud.Tests-shard-1",
      "project": "src/tests/Cloud.Tests/Cloud.Tests.csproj",
      "filter": "Category!=FlakyIntegrationTest&(FullyQualifiedName=Ns.A.One|FullyQualifiedName=Ns.A.Two)",
      "estimatedSeconds": 142
    }
  ]
}
```

## Top level

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `repoName` | string | yes | Names the per-host directory `~/.flock/<repoName>/` (bare mirror and worktree pool). Letters, digits, `.`, `_`, `-`. |
| `runsettings` | string or null | no | Repo-relative path of a `.runsettings` file. Used as the base for each shard's generated runsettings (see below). Read from the snapshot commit, so uncommitted edits count. |
| `shards` | array | yes | At least one shard. |
| `environment` | object or null | no | A test AppHost each host keeps warm across runs: `{ "appHost": "<repo-relative .csproj>", "readyTimeoutSeconds": 180 }` (timeout optional, default 180). See [warm-env.md](warm-env.md). |
| `requires` | array of strings | no | Tools every shard needs on the machine that runs it. A command name is looked up on `PATH` (`"ffmpeg"`); a path (`~/` is the home directory) may end in a `*` glob (`"~/.cache/ms-playwright/chromium-*"`). Fleet mode ([fleet.md](fleet.md)) never hands a shard to a machine that lacks one; SSH mode ignores it. |

## Shard

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | Unique within the plan. Used in file names (`<id>.trx`), so letters, digits, `.`, `_`, `-` only. |
| `project` | string | yes | Repo-relative path of the test `.csproj`, forward slashes, no `..`. Each distinct project is built once per host (`dotnet build -c Release`, with the snapshot commit kept out of the build so later runs build incrementally; see fleet.md). Its file name without extension keys `class-timings.json`. |
| `filter` | string or null | no | VSTest filter expression. Opaque to flock: never parsed or rewritten. Null or missing runs the whole project. |
| `estimatedSeconds` | number or null | no | Expected duration, `>= 0`. Shards run longest first; null sorts after every known estimate, keeping plan order among themselves. |
| `requires` | array of strings | no | Tools this shard needs, in addition to the plan's `requires` (same syntax). |

Unknown fields are ignored, so the planner can add fields without breaking older flock versions.

## How the filter reaches `dotnet test`

Shard filters list every test method and can be far larger than the 128 KiB Linux allows for a single
`exec` argument (E2BIG), so flock never passes `--filter`. For each attempt it writes
`~/.flock/runs/<runId>/<host>.<id>.a<attempt>.runsettings` on the host: the plan's `runsettings` file (or
`<RunSettings />` when there is none) with the filter set as `RunSettings/RunConfiguration/TestCaseFilter`,
XML-escaped. Every other setting in the base file is kept as is. If the base file already has a
`TestCaseFilter`, the two are combined as `(base)&(shard)`. The shard then runs:

```
dotnet test <project> --no-build -c Release -s <generated.runsettings>
  --logger "trx;LogFileName=<id>.trx" --results-directory ~/.flock/runs/<runId>
```

A shard without a `filter` gets `-s <runsettings>` only when the plan has `runsettings`.
Retries write `<id>.attempt<n>.trx`. A partial retry (only the failed tests, see the README) uses
`FullyQualifiedName=<a>|FullyQualifiedName=<b>` as its filter instead of the shard's, with VSTest's filter operators
(`\ ( ) & | = ! ~`) escaped by a backslash.

## Output: class-timings.json

Every run writes `.flock/runs/<runId>/class-timings.json` next to the TRX files, in the planner's timing-cache
format, built from each shard's per-test results: after a partial retry, the tests it did not rerun keep the first
attempt's durations; after a full retry, the last full attempt counts:

```json
{ "version": 1, "projects": { "Cloud.Tests": { "Cloud.Tests.Media.UploadTests": 1.75 } } }
```

Keys under `projects` are csproj file names without extension; values sum the TRX durations of each class's
tests, in seconds.
