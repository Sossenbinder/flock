# Security

flock runs code on other machines. This page says who can make it do that, what is protected on the way, and where the
protection ends.

**Report a vulnerability** privately: the repository's *Security* tab, *Report a vulnerability*. Please do not open a public
issue. This is a spare-time project without a guaranteed response time. Fixes go into the newest version only.

## In one paragraph

Everyone who may start a run may run any code, as your user, on every machine that takes part. flock adds no sandbox around
tests. The boundary is who holds an SSH key (SSH hosts) or a fleet certificate (fleet), not what they may do with it. Use
flock among machines that are all yours, or whose owners trust each other completely, on a network you control. It is not
made for shared servers, for pull requests from strangers, or for ports open to the internet.

## Who can run code where

| Who | Can |
| --- | --- |
| anyone who can type `flock test` on your machine | run the repository's build and tests here, as with `dotnet test`: MSBuild targets, source generators and tests all execute |
| ... with SSH hosts in `hosts.json` | the same on each of them, as the user of the SSH connection |
| ... with a fleet certificate in `~/.config/flock/fleet/` | the same on every machine of the fleet, as the user the agent runs as |
| a **fleet machine** that was broken into | the same on every other machine of the fleet: agents and clients hold the same kind of certificate |
| whoever holds `ca.key` | make certificates, so all of the above |
| the browser that opened the URL of `flock ui` | start `flock test` in any git repository on this machine, stop runs, drain and wake machines |

That user usually belongs to the `docker` group on machines that run containers, and access to the Docker daemon amounts to
root there.

A clone of an unknown repository is unknown code. `flock test` in it is as dangerous as `dotnet test`, on more machines.

## What leaves your machine

- **The working tree**, to every machine that takes part: committed, changed and untracked files, except what `.gitignore`
  excludes. A `.env` file with secrets that is not ignored goes along. Files go as they are on your disk, so one that a git
  filter encrypts for the repository (git-crypt, say) travels, and lies in your own `.git/objects`, in the clear. The copies stay
  in `~/.flock/` there until they are replaced or cleaned up.
- **Test results**: names, messages, stack traces and output. On a fleet, they also pass through the store and stay there up
  to a week.
- **Nothing to anyone else.** flock has no telemetry and calls no service of its own. Machines download what a build needs
  from the usual places: the .NET installer from `dot.net`, packages from the repository's NuGet feeds, images from their
  registries, and browsers through the repository's own Playwright.

## What protects the connections

**SSH hosts.** Your OpenSSH client, your keys and your `known_hosts`. flock never accepts an unknown host key
(`BatchMode=yes`).

**Fleet.** Mutual TLS on every connection: agents to each other, `flock test` to the agents, everyone to the store.

- `flock fleet init`, which `add-machine --store` runs, makes a certificate authority for this one fleet. Only certificates
  from it are accepted; the system's trust store plays no part. Without one, a connection ends in the TLS handshake.
- Host names are not checked between machines, because addresses at home change. Any certificate of the fleet can stand in
  for any other. This costs nothing further, since each of them allows everything anyway.
- `ca.key` stays on the machine where you set the fleet up. Each machine gets its own key, over SSH, readable only by its
  user. Certificates last two years.
- **There is no revocation.** After a machine was lost, or a key leaked, make a new authority; the old certificates are
  worthless from then on. See [Change a machine, or take one out](docs/fleet.md#change-a-machine-or-take-one-out).
- The store (Redis, port 6390) asks for a certificate too. It keeps its data unencrypted on that machine's disk.
- Agents listen on all of a machine's addresses (ports 11311 and 30311). Use a firewall on a laptop that joins other
  networks.

## The web page

| | Read runs and test output | Start, stop, drain, wake |
| --- | --- | --- |
| `flock ui` | every user and program of this machine (it listens on 127.0.0.1) | only a browser that opened the URL with the token |
| `flock ui --lan` | **everyone on the network, without a login and unencrypted** | nobody |

- The token is in `~/.local/state/flock/ui-token`, readable only by you, and becomes a cookie that is not sent along from
  other sites. Browsers send cookies for `localhost` to every port, so another server you run on this machine and open in the
  same browser sees it.
- Requests with a foreign `Host` header are refused, so another website cannot read the page through your browser (DNS
  rebinding). The page loads nothing from elsewhere and runs only its own scripts.
- On a shared machine, or in a network with people you do not know, leave `--lan` off. An SSH tunnel does the same job: `ssh
  -L 5180:localhost:5180 desktop`.

## Warm environments

The [Aspire dashboard](docs/warm-env.md) of a warm environment listens on the machine's LAN address, over plain HTTP. It
shows connection strings and logs. It asks for a token, a new one at each start of the environment, which is part of the link
that `flock test` and `flock ui` show. `flock ui` shows it only to a browser that may also start and stop runs. Someone who
can read the network's traffic can read it. Databases of the environment listen where your AppHost puts them. Use passwords
that are worth nothing.

## On a network you do not control

SSH and fleet connections stay encrypted and authenticated. Do not use `flock ui --lan` there, and stop warm environments
(`flock env down`) or block port 18888 and up. flock has had no external security audit.
