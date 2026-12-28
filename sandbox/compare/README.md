# Does flock report what `dotnet test` reports?

Four scripts that try to show it does not. They need Python 3, the .NET SDK and an installed `flock`.

## `compare.py`: a repository, both ways

```sh
sandbox/compare/compare.py ~/src/some-repository                         # flock on this machine
sandbox/compare/compare.py ~/src/some-repository --runs local,split,fleet  # and split, and on the fleet
```

It runs `dotnet test -c Release` twice, then `flock test` with every project whole, with every project in three shards, and on the
fleet, and compares every test: name, outcome, number of cases; and the exit code. It reads the results files with code of its own,
so a mistake of flock's in reading them shows. A test that changes its outcome between the two runs of `dotnet test` is listed as
flaky, one whose name changes (random data, addresses) is compared by number. The whole result is in
`.flock/compare/report.json`.

A repository from the internet runs its code during the build already. Compare those in a virtual machine or a container that holds no
credentials; [`../vms`](../vms/README.md) starts three.

### Compared so far

In December 2026, on virtual machines with Linux and x64, each repository as it was then. "Same" means: every test with the same
outcome and the same number of cases, and the same exit code, with every project whole, with every project split, and on a fleet of
two machines.

| Repository | Tests | Runs on | |
| --- | --- | --- | --- |
| Humanizer | 192,597 | xUnit v3, MTP | same |
| NodaTime | 48,561 | NUnit | same, 10 fail in both |
| MathNet.Numerics, `-f net8.0` | 22,529 | NUnit | same |
| Newtonsoft.Json | 7,222 | NUnit | same, 12 fail in both |
| SharpCompress, `-f net10.0` | 6,023 | xUnit v3, MTP | same |
| Shouldly | 3,371 | xUnit v3 and TUnit, MTP | same |
| Spectre.Console | 2,884 | xUnit | same |
| NSubstitute, `-f net10.0` | 900 | NUnit, MTP | same; without `-f`, `dotnet test` fails on Linux and flock leaves .NET Framework out |
| Tomlyn | 2,001 | NUnit | same |
| Scriban | 1,732 | NUnit | same, 1 fails in both |
| FsUnit (F#) | 946 | NUnit, MSTest and xUnit v3, MTP | same |
| SmartEnum | 862 | xUnit | same |
| Moq | 834 | xUnit | same |
| SharpZipLib | 428 | NUnit | same |
| FsCheck (F#) | 366 | xUnit v2 and v3, NUnit, MSTest, MTP | same, red in both |
| CliWrap | 142 | TUnit, MTP | same |
| Visual Basic samples of dotnet/samples | 33 | MSTest, NUnit, xUnit | same |

Mapperly needs more memory than those machines have left: there `dotnet test` loses its test process halfway and is red. Project by
project it gets through, with the 1,842 tests and outcomes that flock had. Kiota could not be compared: `dotnet test` does not get through its build and its tests there, and flock's run is red as well.

## `edges.py`: what test frameworks lose

```sh
sandbox/compare/edges.py /some/new/directory
```

Makes two small repositories and gives them to `compare.py`. One has NUnit tests with names that a filter loses (control characters,
quotes, `[Explicit]`, inconclusive ones). The other has xUnit v3 tests that cannot even start; xUnit v3 3.2 writes a results file for
them without naming them and ends with 0. CI runs it on every push.

## `steps.py`: always the code in the working tree

```sh
sandbox/compare/steps.py /some/new/directory --steps 30            # prints its seed; --seed N repeats it
sandbox/compare/steps.py /some/new/directory --minutes 60 --fleet
```

It makes a small solution, changes something at random (edits, renames, deletions, old and equal timestamps, branches, stashes,
package versions, embedded resources, symlinks, line endings, files git was told to look past, projects and frameworks), runs `flock test`, and runs `dotnet test` in a fresh copy of
the tree. Every value a build can get wrong is part of a test's name, so an old file anywhere shows as a different test. It stops at the
first difference and leaves both trees there. CI runs it on every push, with a new seed each time, on one machine and on a fleet.

## `break.sh`: with things breaking

`break.sh WHAT MACHINE` kills an agent, restarts or stops the store, cuts or slows the network, fills the disk, sets the clock wrong or
freezes the agent, and repairs it after a while. With `--disturb 'break.sh network-cut desktop WAIT FOR' --may-fail`, `steps.py`
does that at random moments. A run may then end red and say why. It may not be green with another result than the fresh copy, it may not
hang, and the next run has to be right again. Only for machines you can throw away.
