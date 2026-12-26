#!/usr/bin/env bash
# Three virtual machines, each with its own kernel, systemd, sshd and firewall, on a network of their own: the setup in
# docs/fleet.md on what a user has. Needs KVM, qemu, cloud-image-utils and an ssh client; no root. See sandbox/vms/README.md.
#   vms.sh up [name]...            laptop server desktop (default: all three), from nothing
#   vms.sh ssh <name> [command]    a shell (or a command) as dev on that machine
#   vms.sh kill|start <name>       pull its plug; switch it on again
#   vms.sh cable <name> off|on     its LAN cable
#   vms.sh down                    stop and delete them
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
state="${FLOCK_VMS:-$here/../.out/vms}"
image_url="${FLOCK_VM_IMAGE:-https://cloud-images.ubuntu.com/minimal/releases/noble/release/ubuntu-24.04-minimal-cloudimg-amd64.img}"
declare -A number=([laptop]=10 [server]=11 [desktop]=12)
declare -A memory=([laptop]="${LAPTOP_MB:-3072}" [server]="${SERVER_MB:-4096}" [desktop]="${DESKTOP_MB:-4096}")
lan=10.88.0

on() {
  local vm="$1"; shift
  ssh -i "$state/id" -p $((2200 + number[$vm])) -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR \
    -o ConnectTimeout=5 -o ServerAliveInterval=5 dev@127.0.0.1 "$@"
}

# What docs/fleet.md asks for: the .NET SDK where flock is installed, Docker on the always-on machine, SSH everywhere.
seed() {
  local vm="$1" d="$state/$1" packages commands=""
  case "$vm" in
    laptop) packages='dotnet-sdk-10.0, git, curl' ;;
    server) packages='docker.io, ufw, curl' ;;
    desktop) packages='ufw, curl' ;;
  esac
  [ "$vm" = laptop ] || commands='runcmd: ["ufw allow 22/tcp", "ufw --force enable"]'
  cat > "$d/network" <<EOF
version: 2
ethernets:
  internet: { match: { macaddress: "52:54:00:88:01:${number[$vm]}" }, set-name: internet, dhcp4: true }
  lan: { match: { macaddress: "52:54:00:88:00:${number[$vm]}" }, set-name: lan, addresses: [$lan.${number[$vm]}/24] }
EOF
  cat > "$d/user" <<EOF
#cloud-config
hostname: $vm
users:
  - { name: dev, shell: /bin/bash, sudo: "ALL=(ALL) NOPASSWD:ALL", ssh_authorized_keys: ["$(cat "$state/id.pub")"] }
write_files:
  - { path: /etc/hosts, append: true, content: "$lan.10 laptop\n$lan.11 server\n$lan.12 desktop\n" }
package_update: true
packages: [$packages]
$commands
EOF
  echo "instance-id: $vm-$(date +%s)" > "$d/meta"
  cloud-localds --network-config="$d/network" "$d/seed.img" "$d/user" "$d/meta"
}

# Two network cards: "internet" (qemu's own NAT, with port 22 forwarded to this host) and "lan" (a multicast socket the
# machines share), so nothing here needs root.
start() {
  local vm="$1" d="$state/$1" nr="${number[$1]}"
  qemu-system-x86_64 -name "$vm" -enable-kvm -cpu host -smp "${VM_CPUS:-2}" -m "${memory[$vm]}" \
    -drive "file=$d/disk.qcow2,if=virtio,cache=unsafe" -drive "file=$d/seed.img,if=virtio,format=raw,readonly=on" \
    -netdev "user,id=internet,hostfwd=tcp:127.0.0.1:$((2200 + nr))-:22" -device "virtio-net-pci,netdev=internet,mac=52:54:00:88:01:$nr" \
    -netdev "socket,id=lan,mcast=230.88.0.1:8800,localaddr=127.0.0.1" -device "virtio-net-pci,id=lancard,netdev=lan,mac=52:54:00:88:00:$nr" \
    -device virtio-rng-pci -display none -serial "file:$d/console.log" -monitor "unix:$d/monitor,server,nowait" -pidfile "$d/pid" -daemonize
}

stop() {
  local p="$state/$1/pid" _
  [ -f "$p" ] || return 0
  kill -9 "$(cat "$p")" 2>/dev/null || true
  for _ in $(seq 50); do kill -0 "$(cat "$p")" 2>/dev/null || break; sleep 0.1; done
  rm -f "$p"
}

wait_for() {
  local vm="$1" _
  for _ in $(seq 120); do
    on "$vm" true 2>/dev/null && return 0
    sleep 2
  done
  echo "$vm does not answer; its console:"
  tail -20 "$state/$vm/console.log"
  return 1
}

monitor() {
  python3 -c '
import socket, sys, time
s = socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); s.settimeout(5)
s.recv(4096); s.sendall((sys.argv[2] + "\n").encode()); time.sleep(0.3)' "$state/$1/monitor" "$2"
}

image() {
  [ -s "$state/base.img" ] && return 0
  local sum
  curl -fsSL --retry 3 -o "$state/base.img.part" "$image_url"
  sum="$(sha256sum "$state/base.img.part" | cut -d' ' -f1)"
  curl -fsSL --retry 3 "$(dirname "$image_url")/SHA256SUMS" | grep -q "^$sum .$(basename "$image_url")\$" || { echo "the image does not match its checksum"; return 1; }
  mv "$state/base.img.part" "$state/base.img"
}

up() {
  local vms=("$@") vm
  [ ${#vms[@]} -gt 0 ] || vms=(server desktop laptop)
  mkdir -p "$state"
  image
  [ -f "$state/id" ] || ssh-keygen -q -t ed25519 -N '' -C sandbox -f "$state/id"
  for vm in "${vms[@]}"; do
    stop "$vm"
    rm -rf "${state:?}/$vm"
    mkdir -p "$state/$vm"
    qemu-img create -q -f qcow2 -b "$state/base.img" -F qcow2 "$state/$vm/disk.qcow2" 30G
    seed "$vm"
    start "$vm"
  done
  for vm in "${vms[@]}"; do
    wait_for "$vm"
    # 2: done, with a warning about the configuration's style.
    on "$vm" 'cloud-init status --wait >/dev/null; r=$?; [ $r -eq 0 ] || [ $r -eq 2 ] || { sudo tail -30 /var/log/cloud-init-output.log; exit 1; }'
    echo "$vm: $lan.${number[$vm]}, Linux $(on "$vm" uname -r)"
  done
  if [[ " ${vms[*]} " == *" laptop "* ]]; then
    on laptop 'cat > ~/.ssh/id_ed25519 && chmod 600 ~/.ssh/id_ed25519' < "$state/id"
    # The first connection asks about the host key: the user's to answer, so it is answered here.
    on laptop 'for h in server desktop; do ssh-keyscan $h 2>/dev/null; done > ~/.ssh/known_hosts'
  fi
}

case "${1:-}" in
  up) shift; up "$@" ;;
  ssh) shift; on "$@" ;;
  kill) stop "$2" ;;
  start) start "$2"; wait_for "$2" ;;
  cable) monitor "$2" "set_link lancard $3" ;;
  down) for vm in laptop server desktop; do stop "$vm"; rm -rf "${state:?}/$vm"; done ;;
  *) sed -n '2,8p' "$0"; exit 2 ;;
esac
