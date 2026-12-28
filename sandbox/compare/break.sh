#!/usr/bin/env bash
# Breaks something in a fleet of virtual machines while `flock test` runs, and repairs it again after a while.
#   break.sh WHAT MACHINE [seconds until it breaks] [seconds until it is repaired]
# WHAT: agent-killed agent-restarted redis-restarted redis-gone network-cut network-slow disk-full clock-ahead clock-behind
#       machine-frozen store-lost. MACHINE is an SSH name with sudo; for redis-* and store-lost the one that runs the store.
# Only for machines one can throw away (sandbox/vms): it changes their clock, network and disk.
set -u
what=$1 machine=$2 wait=${3:-0} for=${4:-15}
on() { ssh -o BatchMode=yes -o ConnectTimeout=20 "$machine" "$@"; }
# What cuts the connection has to repair itself: it runs detached on the machine.
detached() { on "sudo nohup sh -c '$1' >/dev/null 2>&1 &"; }
lan='$(ip -o route get 10.88.0.1 2>/dev/null | sed "s/.* dev \([^ ]*\).*/\1/")'
sleep "$wait"
case $what in
  agent-killed) on systemctl --user kill -s KILL flock-agent ;;
  agent-restarted) on systemctl --user restart flock-agent ;;
  redis-restarted) on docker restart -t 2 flock-redis ;;
  redis-gone) detached "docker kill flock-redis; sleep $for; docker start flock-redis" ;;
  store-lost) on 'docker exec flock-redis sh -c "redis-cli --tls --cert /tls/node.crt --key /tls/node.key --cacert /tls/ca.crt -h \$(hostname -i | cut -d\\  -f1) -p 6390 flushall"' ;;
  network-cut) detached "ip link set lan down; sleep $for; ip link set lan up" ;;
  network-slow) detached "tc qdisc replace dev lan root netem delay 250ms 100ms loss 3% rate 8mbit; sleep $for; tc qdisc del dev lan root" ;;
  disk-full) detached "fallocate -l \$((\$(df --output=avail -B1 / | tail -n 1) - 2000000)) /var/tmp/full; sleep $for; rm -f /var/tmp/full" ;;
  clock-ahead) detached "timedatectl set-ntp false; date -s \"+7 minutes\"; sleep $for; date -s \"-7 minutes\"; timedatectl set-ntp true" ;;
  clock-behind) detached "timedatectl set-ntp false; date -s \"-7 minutes\"; sleep $for; date -s \"+7 minutes\"; timedatectl set-ntp true" ;;
  machine-frozen) detached "pkill -STOP -f [F]lock.dll; sleep $for; pkill -CONT -f [F]lock.dll" ;;
  *) echo "break.sh: unknown: $what" >&2; exit 2 ;;
esac
