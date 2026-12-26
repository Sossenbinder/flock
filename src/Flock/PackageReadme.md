# flock

Run a .NET test suite on all the machines you own. `flock test` splits the tests, sends your working tree (uncommitted
changes included) to every machine that is online, builds and tests there, and brings back one result. xUnit, NUnit, MSTest
and TUnit; nothing to change in the repository. Linux on x64 and arm64; on macOS without a fleet.

```sh
dotnet tool install --global Flock.Cli
cd ~/code/my-app
~/.dotnet/tools/flock test
```

Use the path, or put `~/.dotnet/tools` first on `PATH`: nearly every Linux has another program called `flock`, from
util-linux. If you see `flock: bad file descriptor: 'test'`, that one answered.

Adding machines, the web view, settings and limits: https://github.com/Sossenbinder/Flock

Whoever can start a run can run any code on every machine of the fleet. Read
[SECURITY.md](https://github.com/Sossenbinder/Flock/blob/main/SECURITY.md) first.
