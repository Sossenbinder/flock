# Three virtual machines

[docs/fleet.md](../../docs/fleet.md) taken literally: a laptop, an always-on server and a desktop, each a virtual machine with
its own kernel, systemd, SSH server and firewall (Ubuntu 24.04), on a network of their own. Everything flock does to a machine
is done here over SSH to one that has nothing on it but Ubuntu.

```sh
sandbox/vms/vms.sh up            # about a minute, plus 250 MB of download the first time
sandbox/vms/e2e.sh               # every step below, about seven minutes; exit 1 at the first thing that is wrong
sandbox/vms/vms.sh ssh laptop    # look around: ~/frameworks is the repository, `flock test` runs it
sandbox/vms/vms.sh down
sandbox/vms/vms.sh up debian fedora arch     # three more, with other distributions, to add to the fleet by hand
sandbox/vms/vms.sh up arm        # one with an arm64 processor, emulated: ten minutes until it is ready, and slow after that
```

It needs `/dev/kvm`, `qemu-system-x86_64`, `qemu-img`, `cloud-localds` (package `cloud-image-utils`), Python 3 and about 11 GB
of free memory; no root. The arm64 machine also needs `qemu-system-aarch64` and its firmware (`qemu-efi-aarch64`). State goes to `sandbox/.out/vms`, or where `FLOCK_VMS` says.

| Step of `e2e.sh` | Checks |
| --- | --- |
| `install` | `install.sh` on the laptop, from this source tree |
| `server` | `add-machine --store`: it stops and prints what needs root (Docker group, linger, ports); that line runs as printed; the second call ends with "joined the fleet" |
| `desktop` | the same for a machine without git and ICU; `flock fleet doctor` finds nothing wrong on either |
| `run` | `flock test` on the fleet: [samples/frameworks](../../samples/frameworks), 24 tests passed, 4 flaky, work on both machines, TRX files back on the laptop |
| `restart` | the agent comes back after `systemctl restart`, and after a reboot with nobody logged in |
| `cutoff` | the desktop's network cable is pulled while it runs a shard: the shard moves, the run passes, the desktop joins the same run again once the cable is back |
| `power` | the desktop loses its power during a run: the run passes, and the desktop is back after it starts again |
| `random` | only when named, as CI does: five minutes of [random changes](../compare/README.md) to a repository, each tested on the fleet while agents are killed, against `dotnet test` in a fresh copy |
| `update` | after `install.sh` with a changed source, `flock test` brings both agents to the new build first |

`sandbox/vms/demo.sh` takes the pictures of the README and of docs/ui.md from a real run on these machines, and the recording of
the terminal (`cast.py`). It needs the steps `install server desktop` done, and Node with playwright.

Single steps: `sandbox/vms/e2e.sh cutoff power`. The logs of each step are in `results/` in the state directory.
CI runs all of it on every push (`machines` in `.github/workflows/ci.yml`).
