#!/usr/bin/env bash
# Three virtual machines, each with its own kernel, systemd, sshd and firewall, on a network of their own: the setup in
# docs/fleet.md on what a user has. Needs KVM, qemu, cloud-image-utils and an ssh client; no root. See sandbox/vms/README.md.
#   vms.sh up [name]...            laptop server desktop (default: all three, Ubuntu), from nothing;
#                                  debian, fedora and arch add a machine with that distribution, arm one with an arm64
#                                  processor, emulated and therefore slow (qemu-system-aarch64, qemu-efi-aarch64)
#   vms.sh ssh <name> [command]    a shell (or a command) as dev on that machine
#   vms.sh kill|start <name>       pull its plug; switch it on again
#   vms.sh cable <name> off|on     its LAN cable
#   vms.sh down [name]...          stop and delete them (all of them without a name)
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
state="${FLOCK_VMS:-$here/../.out/vms}"
ubuntu="${FLOCK_VM_IMAGE:-https://cloud-images.ubuntu.com/minimal/releases/noble/release/ubuntu-24.04-minimal-cloudimg-amd64.img}"
declare -A image_url=(
  [debian]=https://cloud.debian.org/images/cloud/trixie/latest/debian-13-genericcloud-amd64.qcow2
  [fedora]=https://download.fedoraproject.org/pub/fedora/linux/releases/45/Cloud/x86_64/images/Fedora-Cloud-Base-Generic-45-1.4.x86_64.qcow2
  [arm]=https://cloud-images.ubuntu.com/minimal/releases/noble/release/ubuntu-24.04-minimal-cloudimg-arm64.img
  [arch]=https://geo.mirror.pkgbuild.com/images/latest/Arch-Linux-x86_64-cloudimg.qcow2)
declare -A sums=([debian]=SHA512SUMS [arch]=Arch-Linux-x86_64-cloudimg.qcow2.SHA256)
declare -A number=([laptop]=10 [server]=11 [desktop]=12 [debian]=13 [fedora]=14 [arch]=15 [arm]=16)
declare -A memory=([laptop]="${LAPTOP_MB:-3072}" [server]="${SERVER_MB:-4096}" [desktop]="${DESKTOP_MB:-4096}" [debian]=4096 [fedora]=4096 [arch]=4096 [arm]=3072)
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
    debian | arm) packages='ufw, curl' ;;
    fedora) packages='firewalld' commands='runcmd: ["systemctl enable --now firewalld"]' ;; # ssh is open there by default
    arch) packages='curl' ;;
  esac
  [[ ! $packages == *ufw* ]] || commands='runcmd: ["ufw allow 22/tcp", "ufw --force enable"]'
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
  - { path: /etc/hosts, append: true, content: "$lan.10 laptop\n$lan.11 server\n$lan.12 desktop\n$lan.13 debian\n$lan.14 fedora\n$lan.15 arch\n$lan.16 arm\n" }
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
  local machine=(qemu-system-x86_64 -enable-kvm -cpu host)
  [ "$vm" != arm ] || machine=(qemu-system-aarch64 -M virt -accel "tcg,thread=multi" -cpu neoverse-n1 -bios /usr/share/qemu-efi-aarch64/QEMU_EFI.fd)
  "${machine[@]}" -name "$vm" -smp "${VM_CPUS:-2}" -m "${memory[$vm]}" \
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
  for _ in $(seq $([ "$vm" = arm ] && echo 600 || echo 120)); do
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

# Downloads the image a machine starts from, if it is not there, and checks it against the list its distribution publishes.
image() {
  local url="${image_url[$1]:-$ubuntu}" file="$state/base${image_url[$1]:+-$1}.img" list
  [ ! -s "$file" ] || return 0
  list="${sums[$1]:-SHA256SUMS}"
  [ "$1" != fedora ] || list="$(basename "$url" | sed -E 's/-Base-Generic-([0-9]+-[0-9.]+)\.(.*)\.qcow2/-\1-\2-CHECKSUM/')"
  curl -fsSL --retry 3 -o "$file.part" "$url"
  curl -fsSL --retry 3 "$(dirname "$url")/$list" | grep -F "$(basename "$url")" | grep -qwE "$(sha256sum "$file.part" | cut -d' ' -f1)|$(sha512sum "$file.part" | cut -d' ' -f1)" \
    || { echo "the image of $1 does not match its checksum"; return 1; }
  mv "$file.part" "$file"
}

up() {
  local vms=("$@") vm
  [ ${#vms[@]} -gt 0 ] || vms=(server desktop laptop)
  mkdir -p "$state"
  for vm in "${vms[@]}"; do image "$vm"; done
  [ -f "$state/id" ] || ssh-keygen -q -t ed25519 -N '' -C sandbox -f "$state/id"
  for vm in "${vms[@]}"; do
    stop "$vm"
    rm -rf "${state:?}/$vm"
    mkdir -p "$state/$vm"
    qemu-img create -q -f qcow2 -b "$state/base${image_url[$vm]:+-$vm}.img" -F qcow2 "$state/$vm/disk.qcow2" "${VM_DISK:-30G}"
    seed "$vm"
    start "$vm"
  done
  for vm in "${vms[@]}"; do
    wait_for "$vm"
    # 2: done, with a warning about the configuration's style.
    on "$vm" 'cloud-init status --wait >/dev/null; r=$?; [ $r -eq 0 ] || [ $r -eq 2 ] || { sudo tail -30 /var/log/cloud-init-output.log; exit 1; }'
    echo "$vm: $lan.${number[$vm]}, Linux $(on "$vm" uname -r)"
  done
  on laptop true 2>/dev/null || return 0
  on laptop 'cat > ~/.ssh/id_ed25519 && chmod 600 ~/.ssh/id_ed25519' < "$state/id"
  # The first connection asks about the host key: the user's to answer, so it is answered here.
  on laptop 'for h in server desktop debian fedora arch arm; do ssh-keyscan $h 2>/dev/null || true; done > ~/.ssh/known_hosts'
}

case "${1:-}" in
  up) shift; up "$@" ;;
  ssh) shift; on "$@" ;;
  kill) stop "$2" ;;
  start) start "$2"; wait_for "$2" ;;
  cable) monitor "$2" "set_link lancard $3" ;;
  down) shift; [ $# -gt 0 ] || set -- "${!number[@]}"; for vm; do stop "$vm"; rm -rf "${state:?}/$vm"; done ;;
  *) sed -n '2,11p' "$0"; exit 2 ;;
esac
