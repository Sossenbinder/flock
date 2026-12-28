# Contributing

Bug reports help most, above all "flock cannot run this public repository", with its URL. Before a larger change, please open
an issue first, so that we agree on it before you spend the time. This is a spare-time project; an answer can take a while.

## Build and test

Linux with the .NET 10 SDK, git and util-linux (on macOS, the tests of what needs Linux are skipped). Docker only for the sandboxes and samples. In a container, start it with
`docker run --init`: the tests end processes, and something has to reap them.

```sh
dotnet build Flock.slnx
dotnet test --solution Flock.slnx    # under a minute; starts real processes, needs no network and no Docker
./install.sh                         # your build as the global tool
```

Warnings are errors in `src/Flock`. Every async test has a limit of 120 s (`TestTimeout.cs`).

A test belongs to every bug fix. If the bug needs several machines to show, one of these can reproduce it on your own:

| | Shows | Needs |
| --- | --- | --- |
| [samples/frameworks](samples/frameworks) | MSTest, NUnit, TUnit and xUnit.net v3 in one repository, with a flaky test in each: copy it out of this repository and run `flock test` there | |
| [sandbox/compare](sandbox/compare/README.md) | a repository, or random changes to one, with `dotnet test` and with flock, compared test by test | Python 3 |
| [sandbox/vms](sandbox/vms/README.md) | the whole setup from [docs/fleet.md](docs/fleet.md) on three virtual machines, from nothing, with a cut cable and a power loss. CI runs it | KVM, qemu |
| [sandbox/fleet](sandbox/fleet/README.md) | a fleet of three agents with CPU and memory limits, and scripted scenarios: kill, pause, join, churn, updates | Docker |
| [sandbox](sandbox/README.md) | SSH hosts: two hosts and a client | Docker |
| [sandbox/machines](sandbox/machines/README.md) | systemd, a firewall and a Docker daemon per machine, reboots, slow links | Docker, privileged containers |
| [sandbox/ui](docs/ui.md#working-on-it) | the web view with a small fleet of local processes, and screenshots of every page | Docker, Node.js |

## Where things are

[docs/architecture.md](docs/architecture.md) explains the parts and why they are as they are. In short: `src/Flock` holds
everything, `src/Flock/Fleet` the fleet, `src/Flock/Ui` the web view (plain JavaScript, no build step).

Three habits of this code base:

- **Say why, not what,** in comments and commit messages.
- **An error tells the user what to do next,** if possible as a line to copy.
- **Fleet messages only grow.** Machines run different builds for a while. New fields and methods get new ids; changing or
  removing one needs a new `FleetProtocol.Version`.

## Security problems

Not in an issue, please: [SECURITY.md](SECURITY.md).

By contributing you agree that your contribution is licensed under the [MIT license](LICENSE).
