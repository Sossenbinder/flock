#!/usr/bin/env bash
# Machines as an owner has them, each a container with its own systemd, address, sshd, Docker daemon and firewall, on a
# network of their own: for the setup in docs/fleet.md taken literally, and for slow links. See sandbox/machines/README.md.
#   machines.sh up [name]...           laptop server desktop (default: all three), from nothing
#   machines.sh ssh <name> [command]   a shell (or a command) as dev on that machine
#   machines.sh install                flock from this source tree on the laptop, and the sample repositories
#   machines.sh slow <name> <mbit>     limit what that machine sends (0: no limit)
#   machines.sh down                   remove them, their volumes and the network
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
out="$repo/sandbox/.out/machines"
net=flock-machines
declare -A address=([laptop]=10.77.0.10 [server]=10.77.0.11 [desktop]=10.77.0.12)

x() { local n="$1"; shift; docker exec -i "flock-machine-$n" "$@"; }
as_dev() { local n="$1"; shift; docker exec -i -u dev -w /home/dev -e HOME=/home/dev "flock-machine-$n" bash -lc '[ -d /run/user/1000 ] && export XDG_RUNTIME_DIR=/run/user/1000; '"$*"; }

up() {
  local names=("$@") n
  [ ${#names[@]} -gt 0 ] || names=(laptop server desktop)
  docker build -q -t flock-machine "$here" >/dev/null
  docker network inspect $net >/dev/null 2>&1 || docker network create --subnet 10.77.0.0/24 $net >/dev/null
  mkdir -p "$out"
  [ -f "$out/id" ] || ssh-keygen -q -t ed25519 -N '' -C sandbox -f "$out/id"
  for n in "${names[@]}"; do
    docker rm -f "flock-machine-$n" >/dev/null 2>&1 || true
    docker volume rm "flock-machine-$n" "flock-machine-$n-containerd" >/dev/null 2>&1 || true
    # Not --privileged: a systemd with the host's devices and /proc/sys could change the host.
    docker run -d --name "flock-machine-$n" --hostname "$n" --label flock.machines=sandbox --network $net --ip "${address[$n]}" \
      --cap-add SYS_ADMIN --cap-add NET_ADMIN --cap-add SYS_PTRACE --cap-add SYS_RESOURCE \
      --security-opt seccomp=unconfined --security-opt apparmor=unconfined --security-opt systempaths=unconfined --cgroupns private \
      --tmpfs /run --tmpfs /run/lock --tmpfs /tmp --memory "${MACHINE_MEMORY:-12g}" --cpus "${MACHINE_CPUS:-6}" \
      -v "flock-machine-$n:/var/lib/docker" -v "flock-machine-$n-containerd:/var/lib/containerd" flock-machine >/dev/null
  done
  for n in "${names[@]}"; do
    for _ in $(seq 60); do
      x "$n" systemctl is-active -q ssh docker 2>/dev/null && break
      sleep 0.5
    done
    x "$n" systemctl is-active ssh docker >/dev/null || { echo "$n did not come up:"; x "$n" systemctl --failed --no-pager; return 1; }
    x "$n" bash -c 'install -o dev -g dev -m 600 /dev/stdin /home/dev/.ssh/authorized_keys' < "$out/id.pub"
    echo "$n: ${address[$n]}, Docker $(x "$n" docker version --format '{{.Server.Version}}')"
  done
  # The laptop is the one the owner sits at: its key opens the others. The first connection asks about the host key; that
  # is the owner's to answer, so it is answered here.
  if docker inspect flock-machine-laptop >/dev/null 2>&1; then
    x laptop bash -c 'install -o dev -g dev -m 600 /dev/stdin /home/dev/.ssh/id_ed25519' < "$out/id"
    x laptop loginctl enable-linger dev # the owner is logged in there
    as_dev laptop 'rm -f ~/.ssh/known_hosts; for h in server desktop; do ssh-keyscan $h 2>/dev/null; done > ~/.ssh/known_hosts'
  fi
}

install() {
  local v="0.1.0-dev.$(date +%Y%m%d%H%M%S)" w
  rm -rf "$out/nupkg"
  dotnet pack "$repo/src/Flock" -c Release -p:Version="$v" -o "$out/nupkg" -v quiet -nologo >/dev/null
  if ! x laptop test -e /usr/local/bin/dotnet; then
    # Microsoft's build: the host's own may need a newer glibc than Ubuntu's.
    [ -x "$out/dotnet/dotnet" ] || { curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$out/dotnet-install.sh"; bash "$out/dotnet-install.sh" --channel 10.0 --install-dir "$out/dotnet" >/dev/null; }
    docker cp -q "$out/dotnet" flock-machine-laptop:/usr/share/dotnet
    x laptop bash -c 'ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet; apt-get update -qq; DEBIAN_FRONTEND=noninteractive apt-get install -y -qq libicu74 >/dev/null 2>&1'
  fi
  docker cp -q "$out/nupkg" flock-machine-laptop:/home/dev/nupkg-new
  x laptop bash -c 'rm -rf /home/dev/nupkg && mv /home/dev/nupkg-new /home/dev/nupkg && chown -R dev:dev /home/dev/nupkg'
  as_dev laptop "grep -q dotnet/tools ~/.profile || echo 'export PATH=\"\$HOME/.dotnet/tools:\$PATH\"' >> ~/.profile
    dotnet tool update --global --add-source ~/nupkg --version $v --allow-downgrade Flock.Cli | tail -n 1"
  for w in sample images aspire-env aspire-testing; do
    local src; src="$(find "$repo/sandbox/$w" "$repo/samples/$w" -maxdepth 0 2>/dev/null | head -n 1 || true)"
    [ -n "$src" ] || continue
    (cd "$src" && git ls-files -z | tar --null -T - -c) | x laptop bash -c "[ -d /home/dev/work/$w/.git ] || { mkdir -p /home/dev/work/$w && tar -x -C /home/dev/work/$w && chown -R dev:dev /home/dev/work; }"
    as_dev laptop "cd ~/work/$w && [ -d .git ] || (cd ~/work/$w && git init -q -b main && git add -A && git -c user.name=s -c user.email=s@localhost commit -qm $w)"
  done
}

slow() {
  x "$1" tc qdisc del dev eth0 root >/dev/null 2>&1 || true
  # What a router or access point does: a rate, and a queue in front of it that holds about half a second.
  [ "$2" = 0 ] || x "$1" tc qdisc add dev eth0 root netem delay 3ms rate "${2}mbit" limit $(( $2 * 1000000 / 8 / 1500 / 2 + 10 ))
  x "$1" tc qdisc show dev eth0
}

case "${1:-}" in
  up) shift; up "$@" ;;
  install) install ;;
  ssh) n="$2"; shift 2; if [ $# -eq 0 ]; then docker exec -it -u dev -w /home/dev "flock-machine-$n" bash -l; else as_dev "$n" "$@"; fi ;;
  root) n="$2"; shift 2; x "$n" bash -c "$*" ;;
  slow) shift; slow "$@" ;;
  down)
    docker ps -aq --filter label=flock.machines=sandbox | xargs -r docker rm -f >/dev/null
    for n in "${!address[@]}"; do docker volume rm "flock-machine-$n" "flock-machine-$n-containerd" >/dev/null 2>&1 || true; done
    docker network rm $net >/dev/null 2>&1 || true
    rm -rf "$out" ;;
  *) sed -n '2,10p' "$0"; exit 2 ;;
esac
