# Fleet mode

Every machine runs a small agent. `flock test` finds the agents that are online, sends them your working tree, and they pull
test shards until the run is done. Machines can join and leave while a run is going on. A laptop, a desktop and an always-on
box are enough.

How it works inside and why: [architecture.md](architecture.md).

- [Before you start](#before-you-start)
- [Set up](#set-up)
- [Daily use](#daily-use)
- [Change a machine, or take one out](#change-a-machine-or-take-one-out)
- [When something is wrong](#when-something-is-wrong)
- [What to expect](#what-to-expect)
- [Reference](#reference): fleet.json, files, ports
- [Security](#security)

## Before you start

| Role | What it needs |
| --- | --- |
| **Your laptop** (where you type) | Linux, the .NET 10 SDK, flock ([install](../README.md#quick-start)). It keeps the fleet's certificate authority |
| **One always-on machine** | Linux with Docker. It holds the fleet's store (Redis) and usually runs an agent too. While it is off, no run can start on the fleet |
| **Any other machine** | Linux; Docker if the tests use containers. It may come and go |

Every machine also needs an SSH server, `curl` or `wget`, 10 GB free in the home directory, and systemd if the agent is to
come back after a reboot. .NET need not be there: flock installs it for its own user, without root.

- **SSH from the laptop to every machine, without a password prompt.** Connect once by hand, so its host key is known, and
  run `ssh-copy-id me@server` if it asks for a password (without a key yet, `ssh-keygen` first). SSH is only for setting up,
  updating and checking machines; runs do not use it.
- **Addresses that stay.** Certificates and settings carry each machine's LAN address. Give the always-on machine, at least,
  a fixed one (a DHCP reservation in the router).
- **Ports open on the LAN**, if a machine has a firewall. The setup prints the commands:

| On | Port | For |
| --- | --- | --- |
| the always-on machine | 6390/tcp | the store |
| every machine with an agent | 11311/tcp, 30311/tcp | agents among themselves; `flock test` to the agents |
| the laptop | none, unless it runs an agent too | |
| machines with a [warm environment](warm-env.md), optional | 18888/tcp and up | its Aspire dashboard, linked from `flock ui` |

## Set up

Run these on the laptop, inside the repository whose tests you want to run (your own, not flock's). `me@server` is the
always-on machine as you reach it over SSH.

**1. The always-on machine.** This creates the fleet and makes the machine its first agent:

```sh
flock fleet add-machine server --ssh me@server --store --repo .
```

`--repo .` also installs the .NET SDK your tests need there. `--slots` says how many shards the machine runs at once, if
flock's own choice does not suit it ([more](#change-a-machine-or-take-one-out)).

**2. What needs root.** flock never uses sudo. It prints what is missing, also as one line to paste:

```
  or everything on server in one go from here (sudo asks once):
    ssh -t me@server 'sudo usermod -aG docker me && sudo ufw allow 6390/tcp && …'
```

Run that line, then the command from step 1 again (arrow up); when it said `is set up, but …`, the machine joins without
that. If you are logged in to that machine's desktop and the line put you into the `docker` group, log out there and in
again. The command ends with:

```
[server] joined the fleet: server (2 slot(s), 16 CPUs at 3 %, 29120 MB free)
```

**3. Every other machine**, the same way:

```sh
flock fleet add-machine desktop --ssh me@desktop --repo . --transient
```

`--transient` is for machines that come and go. They run shards like any other, but do not coordinate a run while another
machine is there.

**4. The laptop as a worker** (optional). Until you do this, the laptop only starts runs:

```sh
flock fleet install-agent --start --transient
```

It prints what needs root here: open ports if there is a firewall, and "linger", so the agent runs while you are logged out.

**5. Check, and run:**

```sh
flock fleet doctor     # checks the store and every machine you added, and prints the fix for each problem
flock test
```

The first line of `flock test` says where it runs: `mode: fleet (desktop, server online)`. The first run on a machine is
slower: it restores packages, builds everything and gets its Docker images.

**Another repository** needs nothing more, unless it needs another .NET: then run `flock fleet add-machine <name> --ssh …
--repo .` in it. **A second laptop** that starts runs needs flock, a certificate (`flock fleet cert laptop2 --san <its
address>` on the first laptop; the files go into `~/.config/flock/fleet/` on the second) and a
[`fleet.json`](#configflockfleetjson) with the same `clusterId` and `redis`. Only the first can add and update machines.

A repository can keep its settings (test projects, filters, tools, a warm Aspire environment) in a checked-in
[`.flock.json`](usage.md#settings-in-the-repository).

## Daily use

```sh
flock test                       # the fleet if an agent is online, else hosts.json, else this machine
flock test --fleet               # only the fleet: wait for an agent instead of running here
flock test --host server         # only this machine
flock fleet status               # machines, slots, load, warm environments, active runs
flock ui                         # runs, machines and history in the browser
```

**Another evening, the desktop is asleep.** Runs use whoever is online; the desktop joins the current run when it comes up.
`flock fleet wake desktop` wakes it (Wake-on-LAN must be on in its firmware and network card: `sudo ethtool -s <nic> wol g`).
`"wakeOnRun": true` in the laptop's `fleet.json` does so at the start of every run.

**You need the desktop for yourself.** `flock fleet drain desktop` lets it finish its shards and take no new ones, also after
a reboot. `flock fleet drain desktop --off` ends that. Type it on the laptop, or use the button on the Fleet page of `flock
ui`; on the desktop itself `flock` is another program.

**You updated flock.** `./install.sh`, then `flock test`: it first brings the agents that are online and idle to the same
build (about 6 s). `flock fleet update` does the same without a run. A machine that is off or busy is updated by a later run.

**Nobody is online.** `flock test` says so and runs on the hosts in `hosts.json`, or on the laptop alone. In the two minutes
after a machine lost its power it still counts as online; `flock test` then waits for it (`--agent-wait`, 120 s) unless you
say `--local`.

## Change a machine, or take one out

`add-machine` can be run again at any time. It keeps what is there and changes only what you name:

```sh
flock fleet add-machine desktop --ssh me@desktop --slots 4            # more shards at once
flock fleet add-machine desktop --ssh me@desktop --transient false
flock fleet add-machine desktop --ssh me@10.0.0.7 --advertise 10.0.0.7   # it has a new address
flock fleet remove-machine desktop   # stops its agent, deletes its certificate, forgets it
```

`remove-machine` leaves the machine's caches; `rm -rf ~/.flock ~/.local/share/flock` there removes them. On the always-on
machine the store stays too: `docker rm -f flock-redis`. The laptop's own agent: `systemctl --user disable --now
flock-agent`.

**The always-on machine has a new address.** Every machine has to learn it, in this order: an agent that still looks for the
store at the old address keeps the others from joining.

```sh
ssh me@10.0.0.5 true                                                       # confirm its host key
flock fleet init --store-ssh me@10.0.0.5                                   # the store and this laptop
flock fleet add-machine desktop --ssh me@desktop --redis 10.0.0.5:6390     # and so on for every other machine
flock fleet add-machine server --ssh me@10.0.0.5 --advertise 10.0.0.5 --redis 10.0.0.5:6390
```

How many slots? A shard is one `dotnet test` with everything it starts. Without `--slots` a machine gets one per 2 CPUs and
2.5 GiB of memory, at most 4. Take 1 when your tests use fixed ports or fixed files, fewer when each starts several containers;
memory shows in `flock fleet status`. While less than 768 MB is free or something else keeps the CPUs busy, an agent leaves shards to the others for up to
30 s, then takes one anyway.

**The certificate authority** lives in `~/.config/flock/fleet-ca` on the laptop. Back it up, with `machines.json` next to it:
without it no machine can be added or updated. If it is lost or its key leaked, move the directory away, run `flock fleet
init --store-ssh me@server` and then `flock fleet update --force`; every machine gets a new certificate (about two minutes).
Certificates last two years. `doctor` warns 30 days before one ends and prints the command that renews it. Do not miss the
store's: with it the whole fleet stops.

## When something is wrong

Start with `flock fleet doctor`. It changes nothing and prints how to fix what it finds.

| You see | Why | Do |
| --- | --- | --- |
| `server needs these root steps first` | the store needs Docker or an open port there | run the printed `ssh -t` line, then the same command again |
| `… is set up, but its firewall keeps ports … closed`, or `… but without linger …` | nobody can reach the agent, or it stops when you log out | run the printed root line; it then joins by itself |
| `did not join within 90 s` | the agent cannot reach the store, or stopped | on the machine: `journalctl --user -u flock-agent -n 50` |
| an agent is gone after you log out | user services end with the last login ("linger" is off) | `sudo loginctl enable-linger $USER` there |
| `doctor` shows `FAIL docker`, or no shard that needs Docker goes there | the user is not in the `docker` group, or the user's services started before that | `sudo usermod -aG docker $USER`, then `sudo systemctl restart user@$(id -u).service` (on a desktop: log out and in) |
| `the store is unreachable` | the always-on machine or its Redis is down, or port 6390 is closed | there: `docker ps`, `docker start flock-redis` |
| `no agent online speaks fleet protocol …` | the agents run another flock | `flock fleet update` |
| `skipped: lacks ffmpeg, which every shard requires`, or a browser it "cannot start without libnss3.so" | a tool in `.flock.json`'s `requires`, or a library it loads, is missing there | install it; `flock fleet doctor` prints the command |
| tests fail on one machine only | something differs there | `flock test --host <machine>`; the run view in `flock ui` shows each attempt's machine and message |
| code goes to a machine at a crawl | Wi-Fi, or a full disk | `flock fleet traffic`; the `disk` line of `doctor` |

## What to expect

- **A machine that disappears** (crash, power, lid closed) loses its shards to the others within about 15 s. They start over
  there and it does not count as a retry. When it is back it joins again.
- **A failed shard** runs once more, on another machine if there is one, and only its failed tests. A test that passes then
  is reported as flaky.
- **The run's coordinator** is one of the agents. If its machine dies, another takes over with nothing lost.
- **The laptop goes to sleep** while a run is on: after two minutes the run is cancelled.
- **Only changes travel.** A file that no machine has yet leaves the laptop once; after that, machines copy it from each
  other. The same goes for NuGet packages, Playwright's browser and the Docker images of Testcontainers and Aspire: a new
  machine gets them from one that has them, and from the internet only what nobody has.
- **Bulk copies give way** on a slow link, so Wi-Fi is fine, only slower for a new machine. If a run ends before a machine
  has its Docker images, the copy goes on in the background for the next run.
- **Disk.** Agents delete their old runs and environments after 14 days and unused files after a day. Docker images and the
  NuGet folder are yours to prune (`docker image prune`, `dotnet nuget locals`).

Limits:

- Linux machines only ([which](usage.md#platforms)), and all on one network, or joined by a VPN.
- One store. Without the always-on machine there is no fleet run; `flock test` then falls back as above.
- The tests run in a git repository with a single empty commit, without the history, branches or remotes of yours. Tests that
  look for the repository's root find it, but version tools compute another version than on your machine.
- System packages (ffmpeg, a browser's shared libraries) need root and stay with you; `add-machine` and `doctor` print the
  command.
- An image tagged `latest`, or one a machine built itself, is not shared; the tests pull or build it.
- In a repository's first run each test project is one shard. Later runs split the long ones by the measured times, so do not
  judge the speed by the first run.

## Reference

### `~/.config/flock/fleet.json`

Written by `add-machine`; edit it and restart the agent (`systemctl --user restart flock-agent`) to change something.
Example: [samples/fleet.json](../samples/fleet.json).

| Key | Default | Meaning |
| --- | --- | --- |
| `clusterId`, `redis` | required | the fleet's name and its store (`host:port`) |
| `tlsDir` | `~/.config/flock/fleet` | `ca.crt`, `node.crt`, `node.key` |
| `advertise` | `127.0.0.1` | this machine's LAN address |
| `name` | the certificate's name | this machine's name |
| `slots` | 1; `add-machine` and `install-agent` write what suits the machine | shards at once |
| `transient` | false | coordinates no run while another machine is there |
| `wakeOnRun` | false | for `flock test` here: wake sleeping machines first |
| `dotnet` | `dotnet` on `PATH` | the dotnet that builds and tests |
| `flockHome` | `~/.flock` | worktrees and caches; keep it outside any repository (`dotnet test` looks for `global.json` in parent directories) |
| `siloPort`, `gatewayPort` | 11311, 30311 | the agent's ports |
| `probeTimeoutSeconds` | 3 | how long an agent waits for another's answer; three misses in a row and it counts as gone |

`FLOCK_FLEET_FILE` or `--fleet-file` names another file, for a second fleet or a test.

### Files

| Where | What |
| --- | --- |
| `~/.config/flock/fleet-ca/` | laptop only: the certificate authority. `ca.key` never leaves it |
| `~/.config/flock/machines.json` | laptop only: the machines `add-machine` set up, for `update`, `doctor` and `wake` |
| `~/.config/flock/fleet.json`, `fleet/` | every machine: settings and certificate |
| `~/.config/flock/redis/` | the always-on machine: the store's certificate and data |
| `~/.local/share/flock/app/` | machines set up with `add-machine`: flock itself |
| `~/.config/systemd/user/flock-agent.service` | the agent. Logs: `journalctl --user -u flock-agent` |
| `~/.flock/<repo>/wt-0`, `wt-1` | worktrees with their build output |
| `~/.flock/store/` | the content store: code, results, offered packages. A cache; deleting it is safe |

### Commands

`flock fleet --help` lists them all, `flock fleet <command> --help` the options. Those not mentioned above:

| | |
| --- | --- |
| `flock fleet traffic [--seconds 30]` | what each machine sends and receives |
| `flock fleet init`, `flock fleet cert <name>` | the parts of `add-machine`, for a machine without SSH: install .NET and flock there, put the files of `cert` into its `~/.config/flock/fleet/`, write its [fleet.json](../samples/fleet.json), then `flock fleet install-agent --start`. `doctor` and updates leave it out |
| `flock agent` | the agent in the foreground (containers, other init systems) |

## Security

The full picture, with what to do after a leak: [SECURITY.md](../SECURITY.md). In short:

- **Every connection is mutual TLS with the fleet's own certificate authority.** Without a certificate from it nobody gets
  anywhere: not into the store, not to an agent.
- **A fleet certificate allows everything.** Whoever holds one can start a run, and a run is code that the agents execute as
  your user, with your Docker access (usually equal to root). Use a fleet only among machines you trust alike.
- **`ca.key` stays on the laptop.** Node keys are readable by their user only. There is no revocation list: after a leak,
  make a new authority ([above](#change-a-machine-or-take-one-out)).
- **The store** sees plans, failure messages and stack traces in plain text. It listens on the machine's LAN address.
- **`flock ui --lan`** is plain HTTP without a login: anyone on the network can read runs and test output, and change
  nothing. A warm environment's Aspire dashboard is plain HTTP too and asks for the token in its link.
