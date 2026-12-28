# Using flock

What `flock test` does by itself, the settings a repository can check in, and all commands. Machines are set up in
[fleet.md](fleet.md) (an agent on each) or [ssh-hosts.md](ssh-hosts.md) (a list of hosts).

## How a run is planned

In a repository, `flock test` makes its own plan. It snapshots the working tree (uncommitted and untracked files included,
ignored ones not) without touching your index, HEAD or stash. Every file goes along as it is on disk: line endings, Git LFS and
other filters, and files you told git to look past (`--assume-unchanged`, `--skip-worktree`) included. So do checked-out
submodules, and other repositories inside this one when a solution or project names them; of the rest the first lines say that
they stay out.

- **Test projects**: every `.csproj`, `.fsproj` and `.vbproj` in the snapshot that MSBuild says is a test project: `IsTestProject`, a reference to
  `Microsoft.NET.Test.Sdk`, or an application of Microsoft.Testing.Platform (which `dotnet test` runs only where `global.json`
  selects that platform; elsewhere it fails, or with some versions ends with 0 and runs nothing. In flock both are red). Any package
  can make a test project, also one of a project it references, so flock restores the others here first, as `dotnet test` would. One
  that cannot be restored or read counts as a test project when a solution names it, or when there is no solution, and the run is
  red: `dotnet test` fails there, too. So is one with a project that the only solution names and that is not there, or that git
  ignores. `exclude` leaves it out. That restore writes what `dotnet restore` writes (`obj`, and a `packages.lock.json` where the
  repository uses them). The answer is cached in `.flock/` until a project file, or a file one
  may import, changes.
- **Where `dotnet` runs**: at the repository's root. When the root has no `global.json`, solution or project, in the folder of the
  `global.json` above the project (`src`, usually), as you would.
- **Target frameworks**: every one a project has that runs on Linux, each as a shard of its own. `-f net10.0` picks one.
- **Shards**: one per test project and framework on the first run. After that, long projects are split by test class, from
  the timings of earlier runs (`.flock/timings.json`, updated after every run). A shard aims at 240 s, start-up included, or
  less when there is less to share out: up to three shards per machine, none below 20 s, and fewer when starting them would
  cost more than sharing saves. `shardSeconds` sets it. The last shard of a split project runs every class the others do not
  list, so a class added since still runs.
- **Where**: the [fleet](fleet.md) when one of its agents is online; else the [SSH hosts](ssh-hosts.md) of
  `~/.config/flock/hosts.json`; else this machine alone (a slot per 2 CPUs and 2.5 GiB, at most 4). The first line says
  which and why.
  `--fleet`, `--ssh` or `--local` force one. A suite too short to gain from other machines runs here: once it was green in both
  places, flock compares what it took and says so in the first line. When the suite's size or the set of machines changes, it
  starts over. After a run on other machines it says when this machine alone may be as quick; `flock test --local` finds out.
- **NUnit with many thousands of tests in one project** gains less from splitting: NUnit compares every selected name with
  every test, which can take longer than the tests. So flock remembers how long a project took in one, two or four shards, and
  stays with the quickest.
- **Retries**: a failed shard runs once more, on another machine if there is one, and only its failed tests. A test that
  passes then counts as passed and is listed as flaky; one that is skipped then stays failed. Where a
  framework is told to stop at the first failure (`stopOnFail`, `StopOnError`, `--fail-fast`, `--maximum-failed-tests`), the whole
  shard runs again, for nobody knows what it left out.
- **Time limit**: an attempt counts as hanging after 15 minutes, or four times what the shard took before if that is longer. One
  that was never timed gets an hour. `shardTimeoutMinutes` sets the 15 (and with it the hour). `dotnet test` has no limit.

The checkouts below `~/.flock` keep their build output, so the next run builds only what changed. After a build that was cut off
(Ctrl-C, an agent that was killed, a full disk), or in which something else than a compiler or the restore failed, the checkout is
made anew and everything is built: a file may be there that is only half written.

After 60 s without a line, the terminal says where the run stands ("progress: 3 of 10 shards done, 2 running (Shop.Tests-4 on
server, …)"). Results are in `.flock/runs/<runId>/` (`<machine>/*.trx`, `plan.json`; `.flock/` ignores itself). A failed run
prints the command that runs only what failed: `flock test --plan .flock/runs/<runId>/rerun.json`.

## Where the answer can differ from `dotnet test`

flock runs `dotnet test` itself, so a test passes or fails for the same reasons. Its tests of itself compare the two, on public
repositories and after random changes ([sandbox/compare](../sandbox/compare/README.md)). What remains different, on purpose or
because of the test platform:

- **Retries**: a test that fails and then passes makes `dotnet test` red and flock green, listed as flaky. So does a shard whose test
  process crashes or takes too long and that passes as a whole the second time; it is listed below the table. `--no-retry` ends that.
- **Code analyzers do not run** in flock's build, so what only an analyzer reports as an error does not make a run red. Your
  own build and CI still say it.
- **Every test project** of the repository runs, also one that the solution leaves out. `exclude` in `.flock.json` leaves it out here too.
- **Frameworks** that do not run on Linux (`net48`, `net10.0-windows`) are left out, and the plan says which. `dotnet test` on Linux
  fails on most of them; a project with `EnableWindowsTargeting` can run there, and flock leaves it out all the same.
  With `-f` or `frameworks`, the plan names the projects that have none of them.
- **`-c Release`**, always.
- **A project split into shards** runs its classes in several processes. Tests that depend on what another class left in a static
  field, a file or a port can pass split and fail whole, or the other way round. `"shards": 1` for the project in `.flock.json`
  keeps it whole. A shard asks for its classes by name, so an NUnit test whose arguments contain the full name of another class can
  run, and count, twice. Options a project passes to the testing platform itself (`TestingPlatformCommandLineArguments`), such as
  `--minimum-expected-tests` or `--settings`, count for each shard and can make a split project red. `TestSessionTimeout` is for each
  shard as well.
- **Projects are built by themselves**, not through the solution, so `$(SolutionDir)` is not set; `dotnet test` on a project does the
  same. What only the solution says does not count: a project it builds in Debug or for x64 when asked for Release (the plan has a
  note then), one it does not build at all, and dependencies between projects that are not references. Targets that a
  project without tests hooks after `VSTest`, and those in the outer build of a project with several frameworks, do not run.
- **What an earlier build left** in the output is there in the next one, as in your own folder: a file that a target of the project's
  own copied stays after its source is deleted, where a fresh clone does not have it. Before the next build,
  what tests left or changed there is deleted. When the build does not make a changed file again (a target of your own with a stamp
  in `obj`), flock says which and builds everything anew, for each run in which that happens. Not in `obj`, `node_modules` and folders with a dot (`.next`), and
  on this machine and SSH hosts not while a [warm environment](warm-env.md) runs there.
- **A results file name of the project's own** (`--report-trx-filename` in `TestingPlatformCommandLineArguments`) makes the run red;
  the message names the option.
- **git in the checkout**: there is no history to ask. Tests that call `git describe` or look for a directory `.git`, and builds that
  take their version from tags (MinVer), see a repository of one commit. The commit is not in `InformationalVersion` either.
  Files above the repository (a `Directory.Build.props` or `nuget.config` there) and empty directories are not in the checkout.
- **Ignored files stay behind**: the tests run in a checkout below `~/.flock`, on every machine, also this one. What `.gitignore` names
  is not there, and the path is another.
- **Skipped** counts every test the results file lists as not executed. With NUnit those are also inconclusive tests (`Assume`) and
  `[Explicit]` ones, which `dotnet test` leaves out of its last line.
- **Microsoft.Testing.Platform where `global.json` does not select it**: with `TestingPlatformDotnetTestSupport` (an SDK before 10)
  there are no results flock could read, and without it `dotnet test` may run none of the tests and end with 0. Such a project makes
  the run red, with the reason.

A shard that ended without results, or with results that cannot be read, never counts as passed, whatever its exit code.

## Settings in the repository

A repository can check in `.flock.json` with its defaults (every field optional):

```jsonc
{
  "repoName": "Shop",                            // ~/.flock/<repoName>/ on each machine (default: the directory name)
  "runsettings": "src/tests.runsettings",       // base runsettings for every shard
  "filter": "Category!=Flaky",                  // VSTest syntax; ANDed with every shard's filter
  "environment": { "appHost": "src/tests/Shop.AppHost/Shop.AppHost.csproj" },  // warm-env.md
  "requires": [],                                // tools every shard needs (plan-schema.md)
  "shardSeconds": 120,                           // aim for shards this long (start-up included)
  "projects": {                                  // per test project (csproj name without extension)
    "Shop.Tests": { "requires": ["ffmpeg", "~/.cache/ms-playwright/chromium_headless_shell-1248"], "shards": 6 }
  },
  "exclude": ["Some.Slow.Tests"],                // test projects to leave out
  "frameworks": ["net10.0"],                     // only these target frameworks (default: each that runs on Linux)
  "retry": false,                                // a failed test is not run a second time (default: true)
  "shardTimeoutMinutes": 30,                     // when a shard counts as hanging (default: 15; see "Time limit")
  "testProjects": null                           // or a list of project files instead of finding them
}
```

`--plan <file>` still runs a plan made elsewhere ([plan-schema.md](plan-schema.md)).

## Platforms

| | One machine | Fleet | |
| --- | --- | --- | --- |
| Linux, x64 | yes | yes | tried on Ubuntu 24.04, Debian 13, Fedora 45 (SELinux and firewalld on) and Arch, also mixed in one fleet |
| Linux, arm64 | yes | yes | tried on Ubuntu 24.04, a fleet of two there in containers, and an emulated arm64 machine in one fleet with x64 ones |
| macOS, both processors | yes | no, it says so | no warm environments. A Mac as the one that sends work to [SSH hosts](ssh-hosts.md) is untried |
| Windows | no, it says so | no | inside WSL 2 it is a Linux |

A Linux needs what .NET 10 needs (ICU above all), `bash`, `git` and util-linux. Alpine works after
`apk add bash git util-linux` (BusyBox has a `setsid` and a `flock` of its own, but they lack options); a fleet's agent is untried there.

## Private NuGet feeds

Every machine restores by itself, so every machine needs its own login for a feed that asks for one. flock copies none: the
login in your `~/.nuget/NuGet/NuGet.Config` stays on your machine. Keep the feed's address in the repository's `nuget.config`,
without the login, and run this once on each machine, with the feed's name from there (NuGet joins the two by name):

```sh
cd ~ && dotnet nuget add source https://nuget.corp.example/v3/index.json --name corp \
  --username me --password "$TOKEN" --store-password-in-clear-text
```

On a machine where flock installed .NET, `dotnet` is `~/.dotnet/dotnet`. For a new token, use `dotnet nuget update source
corp` with the same three login options. NuGet can encrypt a password on Windows only, hence the last option; the file is
readable by you alone. Take a token that may only read packages. A machine without a login that the feed accepts says so,
with this command, and the others do its work.

- On a fleet, a machine first copies the packages it lacks from one that has built the repository, private ones too. So a
  machine without a login may still build, as long as no new package is needed. If a machine must not have those packages,
  it does not belong in that fleet.
- A login written into the repository's own `nuget.config` goes along with the code to every machine, even when it is not
  committed. Only `.gitignore` keeps a file back.
- A login in a feed's URL (`https://<user>:<token>@...`) is blanked in the messages, results and web pages of a
  run. The raw output of a build stays on the machine that built, in its `~/.flock/runs`, as NuGet wrote it.

## Commands

```sh
flock test [--fleet|--ssh|--local]   # plan and run; exit 0 when every test passed
           [-f net10.0]              # only these target frameworks
           [--no-retry]              # a failed test makes the run red at once
           [--host desktop,server]   # only these machines
           [--plan plan.json]        # a plan made elsewhere (plan-schema.md), or a failed run's rerun.json
           [--json]                  # the summary as JSON, also in summary.json
           [--include-busy]          # SSH hosts: also those with a high load
           [--agent-wait 120]        # fleet: give up after this many seconds without an agent
flock plan [--out plan.json]         # print (or write) the plan, run nothing
flock ui [--port 5180] [--lan]       # runs, machines and history in the browser
flock fleet add-machine|status|doctor|update|drain|wake|traffic|remove-machine|…   # fleet.md
flock env status [--host a,b] [--repo Shop]              # warm environments per machine: ready, uptime, dashboard
flock env down   [--host a,b] [--repo Shop] [--purge]    # stop them; --purge also removes their containers and volumes
flock hosts setup, flock doctor                          # SSH hosts (ssh-hosts.md); doctor also checks this machine
flock completion bash|zsh|fish                           # Tab completes commands and options; the comment at the end of the line says where to put it
```

`flock test --help` and so on explain each. On a terminal, results are coloured; set `NO_COLOR` for plain text.

Exit codes: 0 passed, 1 failed (tests, or a check that found a problem), 2 wrong usage or configuration, 130 cancelled.

