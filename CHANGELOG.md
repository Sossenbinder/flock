# Changelog

What changes for someone who uses flock. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Before
1.0, a minor version may change commands, settings and file formats; it is noted here when it does.

## Unreleased: 0.1.0

The first version meant for others.

- `flock test` finds a repository's test projects, splits them by the timings of earlier runs, and runs them on this machine,
  on SSH hosts or on a fleet of agents.
- xUnit, NUnit, MSTest and TUnit, on VSTest or Microsoft.Testing.Platform, for every target framework that runs on Linux,
  in C#, F# and Visual Basic.
- A failed test runs once more; if it passes then, it is reported as flaky.
- Fleet: machines may join, leave or disappear during a run. Code, NuGet packages, Playwright browsers and Docker images are
  copied between machines. `flock fleet add-machine` sets a machine up over SSH, `flock fleet doctor` finds what is wrong.
- Warm environments: an Aspire AppHost that stays up on each machine between runs.
- `flock ui`: runs as they happen, machines, history.
