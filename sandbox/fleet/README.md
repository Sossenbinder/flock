# flock fleet sandbox

For real machines (own systemd, firewall, Docker daemon), use [../machines](../machines/README.md).

The Orleans fleet ([docs/fleet.md](../../docs/fleet.md)) on one machine: Redis with mutual TLS, three agents with
different CPU and memory limits, and a client, all containers started by an Aspire AppHost.

| Node | CPUs | Memory | Slots | Silo / gateway port |
| --- | --- | --- | --- | --- |
| `redis` | | | | 6390 (TLS only, client certificate required) |
| `agent-1` | 4 | 6 GB | 2 | 11111 / 30001 |
| `agent-2` | 2 | 4 GB | 1 | 11112 / 30002 |
| `agent-3` | 1 | 3 GB | 1 | 11113 / 30003 (starts only when asked: the join scenario) |
| `client` | | | | none for runs (code and results go over its Orleans connection); live view on 5191 |
| `rogue` | 1 | 2 GB | 1 | 11114 / 30004: a certificate from another CA (must not get in) |
| `agent-p2` | 1 | 2 GB | 1 | 11115 / 30005: a flock build speaking the next fleet protocol (6) |

```sh
sandbox/fleet/fleet.sh setup                      # publish flock, build the image, CA, certificates, configs, sample repos
aspire run --project sandbox/fleet/AppHost        # or: dotnet run --project sandbox/fleet/AppHost (dashboard :18908)
sandbox/fleet/fleet.sh fl test --plan plan.json --fleet   # flock in the client container; live view http://localhost:5191
sandbox/fleet/scenarios.sh all                    # every scenario, logs and numbers in sandbox/fleet/.state/results/
```

`FLEET_DOCKER="agent-1 agent-2" fleet.sh start agent-1 agent-2` gives those agents a Docker daemon of their own (Docker in
Docker, a privileged container per agent) instead of the host's; `scenarios.sh images` uses it to copy images between
them. Testcontainers works there, an Aspire AppHost does not (its containers listen on the daemon's own loopback).

`scenarios.sh bare` is the owner's setup from nothing: two `flock-bare-node` machines (`bare/Dockerfile`: Ubuntu
24.04 with sshd, git, curl and the Docker CLI, no .NET and no ICU) as "server" (sshd 2223, Redis 6392, agent
11151/30051) and "desktop" (sshd 2224, transient, agent 11152/30052), and a fresh "laptop" HOME in the client
container with flock installed as a .NET tool. It runs `fleet init`, `add-machine` (once without ICU, to see the root
step), the ICU install as root, `add-machine` again, `fleet status` and the sample repositories.

`scenarios.sh firstrun` is the owner's flow on the same bare machines: `add-machine server --store` (which sets the
fleet up), `add-machine --repo`, the root step as one `ssh -t` line, and `flock test` with no flags and no plan file.
After it: `push` (a run whose client listens on no socket and has no SSH agent), `doctor`
(healthy, then broken, then fixed), `tools` (agents install Playwright's Chromium without root).
`scenarios.sh samename` checks that two `Tests.csproj` in different folders keep separate timings.
`scenarios.sh transfer` empties the agents' content stores and runs three times (fresh, one line changed, nothing
changed); `peers` starts a machine with an empty store mid-run. Both print where each machine's code came from.
`scenarios.sh update` (after `bare` or `firstrun`) installs a new build on the laptop and checks that `flock test`
updates both agents first. `scenarios.sh auto` runs `flock test` with no flags on the sandbox agents, twice, then
with every agent stopped (it falls back to the client alone).

`fleet.sh start|stop|kill|pause|unpause|restart <node>`, `load|unload <agent>` (busy loops on its CPUs), `status`,
`logs <node>` and `down` drive the nodes by hand; the scenarios use the same commands. `.state/` holds the CA, the
certificates, each agent's flock home and NuGet cache, the client's repositories and every run's events; it is
ignored by git. `rm -rf sandbox/fleet/.state` (after `fleet.sh down`) starts over.

## How it is wired

- **Host network.** Every container uses the host's network. An agent mounts the host's Docker socket, so the
  containers that Testcontainers or the warm Aspire environment start from inside it run next to it on the host,
  with their ports published on the host: on the host network `localhost` is the host, so the connection strings
  they hand out work unchanged, and `TESTCONTAINERS_HOST_OVERRIDE=localhost` keeps Testcontainers (and Ryuk) on it.
  On a bridge network every one of those addresses would need rewriting.
- **Not Aspire container resources.** Aspire 13.6.5 did not start a container given `--network host` as a runtime
  argument (no error; the same container without it started in seconds), so the AppHost runs each node as an
  executable, `fleet.sh run <node>`, which `exec`s `docker run`. The dashboard still shows each node's logs and
  state, and can stop and start them.
- **Same paths inside and out.** Each agent's state lives at the same absolute path in the container and on the
  host, because a bind mount requested from inside an agent (Testcontainers, Aspire) is resolved by the host's
  daemon.
- **Host PID namespace.** Aspire labels a persistent container with the PID of the process that created it, and
  flock's warm-environment cleanup matches containers by that PID. In separate PID namespaces two agents could see
  the same PID, so agents share the host's.
- **One Docker daemon, three agents.** Fixed container names would make the agents share, and purge, each other's
  warm containers; agents export `FLOCK_AGENT`, and `samples/aspire-env` names its Postgres
  `flock-sample-postgres-<agent>` (docs/warm-env.md).
- **Own NuGet cache per agent.** A shared one broke concurrent restores: NuGet's cross-process lock lives in `/tmp`,
  which containers do not share.
- **Agents run as you** (your uid, plus the Docker socket's group), so nothing in `.state/` ends up owned by root.
