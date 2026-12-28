# Does flock report what `dotnet test` reports?

Three scripts that try to show it does not. They need Python 3, the .NET SDK and an installed `flock`.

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
