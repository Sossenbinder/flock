# flock

Run a .NET test suite on all the machines you own. `flock test` splits the tests, sends your working tree to every machine
that is online, builds and tests there, and brings back one result.

[![CI](https://github.com/Sossenbinder/Flock/actions/workflows/ci.yml/badge.svg)](https://github.com/Sossenbinder/Flock/actions/workflows/ci.yml)

![flock test in a terminal: two machines build, share eight shards and retry a flaky test](docs/ui/run.svg)

- **Your working tree, not a commit.** Uncommitted and new files go along. Your index, HEAD and stash stay as they are.
- **Nothing to change in the repository.** No package, no attributes. xUnit, NUnit, MSTest and TUnit, on VSTest or
  Microsoft.Testing.Platform, on every target framework that runs on Linux.
- **The same answer as `dotnet test`.** Every test accounted for, by name and outcome; a run in which one is missing is not green.
  Three scripts [try to prove that wrong](sandbox/compare/README.md), and [the known differences](docs/usage.md#where-the-answer-can-differ-from-dotnet-test) are listed.
- **One queue for all machines.** Test projects are split by how long their classes took last time, and a machine takes the
  next piece when it is free. Machines may join or disappear during a run; the others take over their work.
- **Flaky tests get named.** A failed test runs once more, on another machine if there is one. If it passes then, the run is
  green and the test is listed as flaky.

**Not for you if** your suite takes less than a minute or two, needs Windows, or has only one machine to run on:
[more on that](#is-it-for-you).

**Status: 0.1.** Linux on x64 and arm64; on macOS without a fleet. It was written for one person's machines at home and is
used there; few others have tried it. [Issues](https://github.com/Sossenbinder/Flock/issues) are welcome.

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Linux or macOS
([what works where](docs/usage.md#platforms)). There is no NuGet package yet, so install flock from a clone:

```sh
git clone https://github.com/Sossenbinder/Flock && cd Flock
./install.sh             # builds it, installs it as a global .NET tool, puts ~/.dotnet/tools first on PATH
```

Open a new terminal, go to your own repository and run its tests:

```sh
cd ~/code/my-app
flock test
```

With no other machine set up, this runs on yours alone. It shows whether flock can handle your repository. Most
suites are slower than with `dotnet test` there: flock builds in a copy of its own and runs one project, or piece of one, per
2 CPUs and 2.5 GiB of memory at a time. Only a long project that runs its tests one by one [gets quicker](#what-to-expect), from
the second run on. For speed you add a second machine.

A project that targets several frameworks is tested on each, as with `dotnet test`, so the machine needs those runtimes.
`flock test -f net10.0` picks one.

> **`flock: bad file descriptor: 'test'`?** That is a different program: util-linux, on nearly every Linux, has a `flock` too.
> Open a new terminal, or call this one by its path, `~/.dotnet/tools/flock`. From then on, `flock` typed in a terminal is
> this one, and the other is `/usr/bin/flock`. In scripts, use the path for either.

### Add a machine

You need SSH access to it with a key. The first machine also keeps the fleet's state, in Redis, so it needs Docker and should
be one that is always on:

```sh
flock fleet add-machine server --ssh me@server --store --repo .
```

This installs flock and the .NET SDK your repository needs there, without root. For anything that does need root, such as an
open port, it prints one line to paste. Run that, then the same command again. Then:

```sh
flock test
```

The first line now says `mode: fleet (server online)`. Further machines are added the same way, without `--store`.
[docs/fleet.md](docs/fleet.md) has every step and what to do when one fails. If you would rather not have a service running
on the other machines, a [list of SSH hosts](docs/ssh-hosts.md) works too.

### Watch it

`flock ui` prints a link to a web page with the run as it happens, the machines, and earlier runs: failures with their output
and a command to rerun each, the slowest classes, the flakiest tests. [More](docs/ui.md).

![The web view of a run on two machines: what runs where, and what comes next](docs/ui/run-live-dark.png)

## Is it for you?

**Yes**, if your suite takes minutes on your machine, another machine of yours is idle, and you want the result before you
commit.

**No**, if

- the suite takes less than a minute or two. Copying, building on each machine and starting up cost more than you gain.
- one long test class dominates. flock splits between classes, never inside one.
- your tests need Windows, or macOS and more than one machine.
- the machines belong to people who do not trust each other, or you want to run pull requests from strangers. Whoever can
  start a run can run any code on every machine: [SECURITY.md](SECURITY.md).

| Alternative | What it does | How flock differs |
| --- | --- | --- |
| `dotnet test` | runs test projects next to each other on this machine ([how many](https://learn.microsoft.com/dotnet/core/tools/dotnet-test-mtp)); most frameworks also run classes in parallel | adds other machines |
| a CI matrix, by hand or with [Meziantou.ShardedTest](https://www.meziantou.net/split-dotnet-test-projects-into-shards-with-meziantou-shardedtest.htm) | splits the tests over CI jobs after a push; each job starts fresh | runs before the commit, on your machines, which keep their build output and packages. It does not replace CI |
| [NCrunch](https://www.ncrunch.net/documentation/guides_distributed-processing) with grid nodes | commercial; runs tests while you type, from the IDE, on other machines too | open source; runs when you ask, from a terminal |
| [Meissa](https://github.com/AutomateThePlanet/Meissa) | open source; a test server and agents on several machines | builds on each machine from your working tree, uncommitted changes included |

## What to expect

Three repositories on virtual machines with 4 CPUs each: the same tests, all as Release builds, everything built before, and
flock's timings there from earlier runs. The middle of two to six runs:

| | `dotnet test`, one machine | `flock test`, one machine | `flock test`, two machines |
| --- | --- | --- | --- |
| [Akka.NET](https://github.com/akkadotnet/akka.net), only Akka.Streams.Tests: 2,008 tests | 10 min 15 s | 5 min 7 s | 2 min 45 s |
| [Polly](https://github.com/App-vNext/Polly): 6,218 tests | 41 s | 54 s | 42 s |
| [Math.NET Numerics](https://github.com/mathnet/mathnet-numerics): 21,000 tiny tests | 57 s | 1 min 0 s | 1 min 15 s |

**Half of Akka's gain needs no second machine.** Its settings make xUnit run one test at a time, and those tests mostly wait.
flock runs two pieces of the project at once on each of these machines, in processes of their own: that halves the time, and
the second machine nearly halves it again. The other two gain nothing from flock on
one: `dotnet test` already runs Polly's projects side by side, and NUnit takes longer for Math.NET's test project in pieces than
in one.

A suite of many minutes gains; one of about a minute does not, or gets slower. All virtual machines shared one laptop, and when
that was busy with other work, Polly was slower on two as well. Once a suite has run both ways, with `--local` and on the
fleet, `flock test` uses the quicker one.

- **Each machine builds for itself.** Only changed files travel, and builds are incremental, but the first run on a new
  machine restores and compiles everything. NuGet packages, Playwright browsers and Docker images are copied from a machine
  that has them.
- **The first run in a repository is the slow one.** flock has no timings yet, so each test project is one piece. From the
  second run on it splits them.
- **Tests that share something outside their process**, such as one database or a fixed port, collide when a machine runs
  more than one shard at a time. Testcontainers is fine. For containers that start slowly, flock can keep an Aspire AppHost
  [warm on each machine](docs/warm-env.md).
- **Tests run as Release builds**, where `dotnet test` takes Debug unless told otherwise. Code under `#if DEBUG` and
  `Debug.Assert` is not in them.
- **Tried on**, unchanged and green on one machine that has the .NET SDKs and runtimes each repository asks for: AngleSharp,
  Castle Core, CsvHelper, FluentValidation, FSharp.Control.TaskSeq, Giraffe, markdig, MediatR and Polly. On 17 more, from Moq to
  Humanizer with its 192,597 tests, every test has the same outcome as with `dotnet test`:
  [what was compared](sandbox/compare/README.md#compared-so-far).

## Documentation

| | |
| --- | --- |
| [Using flock](docs/usage.md) | how a run is planned, settings in `.flock.json`, all commands |
| [Fleet](docs/fleet.md), [SSH hosts](docs/ssh-hosts.md) | the two ways to use other machines |
| [Warm environments](docs/warm-env.md) | databases that stay up between runs |
| [Web view](docs/ui.md), [events and API](docs/events.md), [plan format](docs/plan-schema.md) | details, and for tools around flock |
| [Architecture](docs/architecture.md) | how it works and why |
| [Security](SECURITY.md) | who can run code where, and what is protected |
| [Contributing](CONTRIBUTING.md), [changelog](CHANGELOG.md) | |

**Uninstall:** `flock fleet remove-machine <name>` for each machine you added, then `dotnet tool uninstall --global
Flock.Cli`, and delete `~/.flock`, `~/.config/flock`, `~/.local/state/flock` and the `.flock` directory in each repository you
ran it in. The `~/.dotnet/tools` line that install.sh added to your shell's startup file may stay for other .NET tools.

## License

[MIT](LICENSE)
