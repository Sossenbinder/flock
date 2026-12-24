# Machines for testing the setup

Three containers that behave like machines: Ubuntu 24.04 with their own systemd (and user managers), LAN address, sshd, Docker
daemon and `ufw`; no .NET, no ICU, no fleet. They are for what the [fleet sandbox](../fleet/README.md) cannot show, because its
agents share one network, Docker daemon and PID namespace: the documented setup taken literally, reboots, linger and groups,
firewalls, Docker images from a peer, Aspire with a daemon per machine, and slow links.

```sh
sandbox/machines/machines.sh up               # laptop 10.77.0.10, server .11, desktop .12 (12 s once the image is built)
sandbox/machines/machines.sh install          # flock from this source tree and the sample repositories on the laptop
sandbox/machines/machines.sh root server 'ufw allow 22/tcp; ufw --force enable'
sandbox/machines/machines.sh ssh laptop       # you are the owner now: docs/fleet.md, "Set up", with dev@server and dev@desktop
sandbox/machines/machines.sh slow server 20   # server sends at 20 Mbit/s, with a queue as in a home router; 0 ends it
docker restart -t 30 flock-machine-server     # a reboot
sandbox/machines/machines.sh down
```

`dev` has sudo without a password there, so the printed `ssh -t` line runs as it is. After `install` with a new build,
`flock test` on the laptop updates the agents. A run of `~/work/sample` ends with 15 passed and 1 failed: the planted failure passes
on its retry only where the machines share `/shared`, and these share nothing.

The containers are not `--privileged`: a systemd with the host's devices and a writable `/proc/sys` could change the host. They get
the capabilities systemd and Docker need, and the units that would reach past the container (sysctl, modules, udev, consoles)
are masked.

**What the host's kernel must have.** A container cannot load modules. If the host's kernel package was updated without a reboot, some
are missing: `ufw allow 11311,30311/tcp` then fails (`xt_multiport`; allow the two ports one by one), and `slow` needs `sch_netem`.
