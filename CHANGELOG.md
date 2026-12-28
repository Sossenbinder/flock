# Changelog

What changes for someone who uses flock. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Before
1.0, a minor version may change commands, settings and file formats; it is noted here when it does.

## Unreleased: 0.1.0

The first version meant for others.

- `flock test` finds a repository's test projects, splits them by the timings of earlier runs, and runs them on this machine,
  on SSH hosts or on a fleet of agents.
- xUnit, NUnit, MSTest and TUnit, on VSTest or Microsoft.Testing.Platform, for every target framework that runs on Linux,
  in C#, F# and Visual Basic.
- The same tests with the same outcomes as `dotnet test`, checked by `sandbox/compare`: test by test on public repositories, and
  after random changes to a working tree while machines fail. A run in which a test is missing is not green.
- What runs is the working tree byte for byte, also from a git hook or a linked worktree, and nothing of yours is touched.
- A failed test runs once more; if it passes then, it is reported as flaky. `--no-retry`, or `"retry": false` in `.flock.json`,
  switches that off.
- A suite that this machine alone finishes as quickly runs here, and says so in one line; `--fleet` or `--ssh` overrides it.
- A machine runs as many shards at once as its processors and memory allow; `flock fleet add-machine --slots` sets the number.
- A missing .NET runtime or SDK is named before the build, with the command that installs it. So is a private NuGet feed that
  refuses a machine, with the command that logs the machine in.
- Fleet: machines may join, leave or disappear during a run. Code, NuGet packages, Playwright browsers and Docker images are
  copied between machines. `flock fleet add-machine` sets a machine up over SSH, `flock fleet doctor` finds what is wrong.
- Warm environments: an Aspire AppHost that stays up on each machine between runs.
- `flock ui`: runs as they happen, machines, history.
- Linux on x64 and arm64, with machines of different distributions in one fleet; macOS without a fleet; a one-line refusal on
  Windows. `flock completion` for bash, zsh and fish. Colours on a terminal only, and none with `NO_COLOR`.
