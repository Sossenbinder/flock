# Shard plan schema

`flock test` makes this plan itself from the repository's test projects, its `.flock.json` and earlier runs' timings (`flock
plan` prints it). `flock test --plan <file>` runs one made elsewhere, for example by a script that knows more about your
tests. Example: [`samples/plan.json`](../samples/plan.json).

```json
{
  "repoName": "Shop",
  "runsettings": "src/tests.runsettings",
  "shards": [
    {
      "id": "Shop.Tests-shard-1",
      "project": "src/tests/Shop.Tests/Shop.Tests.csproj",
      "filter": "Category!=Flaky&(FullyQualifiedName=Ns.A.One|FullyQualifiedName=Ns.A.Two)",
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
| `project` | string | yes | Repo-relative path of the test `.csproj`, forward slashes, no `..`. Each distinct project is built once per host (`dotnet build -c Release`, with the snapshot commit kept out of the build so later runs build incrementally). Its file name without extension keys `class-timings.json`. |
| `filter` | string or null | no | VSTest filter expression. With VSTest it is passed on unchanged. On Microsoft.Testing.Platform it is passed on or translated, see below. Null or missing runs the whole project. |
| `framework` | string or null | no | The target framework to build and test (`net10.0`), for a project with several. Null or missing: the project as it is. |
| `runtime` | string or null | no | The target framework whose runtime the tests need (`net8.0`). A machine without that runtime says so before it builds and leaves the shard to others. flock fills it in, except for projects that set `RollForward`. |
| `byClass` | boolean | no | flock's own plans say here that the filter ends with a list of classes (`FullyQualifiedName~Ns.A.`). For a project with NUnit alone they are then asked for by their exact names (`FullyQualifiedName=Ns.A`), which NUnit finds much faster. |
| `estimatedSeconds` | number or null | no | Expected duration, `>= 0`. Shards run longest first; null sorts after every known estimate, keeping plan order among themselves. |
| `requires` | array of strings | no | Tools this shard needs, in addition to the plan's `requires` (same syntax). |

Unknown fields are ignored, so the planner can add fields without breaking older flock versions.

## How the filter reaches `dotnet test`

Shard filters list every test method and can be far larger than the 128 KiB Linux allows for a single `exec` argument
(E2BIG), so flock never passes `--filter`. For each attempt it writes
`~/.flock/runs/<runId>/<host>.<id>.a<attempt>.runsettings` on the host: the plan's `runsettings` file (or `<RunSettings />`
when there is none) with the filter set as `RunSettings/RunConfiguration/TestCaseFilter`, XML-escaped. Every other setting in
the base file is kept as is. If the base file already has a `TestCaseFilter`, the two are combined as `(base)&(shard)`. The
shard then runs:

```
dotnet test <project> --no-build -c Release -s <generated.runsettings>
  --logger "trx;LogFileName=<id>.trx" --results-directory ~/.flock/runs/<runId>
```

On **Microsoft.Testing.Platform** (`"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`) there is no logger
and every framework filters its own way:

| Framework | Filter | Results |
| --- | --- | --- |
| MSTest, NUnit | the same generated runsettings | TRX with `Microsoft.Testing.Extensions.TrxReport` |
| xUnit.net v3 | `--filter-class`, `--filter-method`, `--filter-trait`, or `--filter` from version 4 on | TRX built in |
| TUnit | a tree-node filter, for retries only: a TUnit project is one shard | TRX built in |

Without a TRX file flock reads the results from the console output; the project is then not split, and a failed shard runs
again whole. A filter that cannot be expressed exactly fails the shard with a message instead of running other tests than
asked.

A shard without a `filter` gets `-s <runsettings>` only when the plan has `runsettings`. Retries write `<id>.attempt<n>.trx`.
A partial retry (only the failed tests) uses `FullyQualifiedName=<a>|FullyQualifiedName=<b>` as its filter instead of the
shard's, with VSTest's filter operators (`\ ( ) & | = ! ~`) escaped by a backslash.

## Output: class-timings.json

Every run writes `.flock/runs/<runId>/class-timings.json` next to the TRX files, in the planner's timing-cache format, built
from each shard's per-test results: after a partial retry, the tests it did not rerun keep the first attempt's durations;
after a full retry, the last full attempt counts:

```json
{ "version": 1, "projects": { "Shop.Tests": { "Shop.Tests.Media.UploadTests": 1.75 } } }
```

Keys under `projects` are csproj file names without extension; values sum the TRX durations of each class's tests, in
seconds.
