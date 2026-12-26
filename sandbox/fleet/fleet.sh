#!/usr/bin/env bash
# flock fleet sandbox: Redis (mutual TLS) + three agents with different CPU and memory limits + a client, as
# containers on the host network with the host's Docker socket. The Aspire AppHost (sandbox/fleet/AppHost) runs
# `fleet.sh run <node>` for each; the same commands drive the scenarios by hand. See sandbox/fleet/README.md.
#
#   fleet.sh setup                  publish flock, build the image, create the CA, certificates, configs, sample repos
#   fleet.sh run <node>             run a node in the foreground (what the AppHost does)
#   fleet.sh start|stop|kill|pause|unpause|restart <node>
#   fleet.sh load <agent> [n]       busy-loop n CPUs inside an agent (default: all of its CPUs); unload <agent>
#   fleet.sh status                 containers, plus `flock fleet status` from the client
#   fleet.sh fl <flock args...>     run flock in the client container, in /work/sample (or FLOCK_REPO=aspire-env)
#   fleet.sh logs <node>            docker logs -f
#   fleet.sh down                   remove every sandbox container (state in .state/ stays; `rm -rf` it to reset)
#
# FLEET_DOTNET=<dir> (at setup and start): agents build and test with the dotnet in that host directory, mounted
# read-only at the same path (e.g. ~/.dotnet with a newer SDK than the image's).
# FLEET_TRANSIENT="<agent> ..." (at setup): mark these agents transient in their fleet.json (coordinators avoid them).
# FLEET_AGENT_MEMORY=<size> (at start): one memory limit for every agent (large repositories may need more than 6g).
# FLEET_PLAYWRIGHT=<dir> (at start): a host Playwright browser cache (~/.cache/ms-playwright) for the agents, read-only.
# FLEET_DOCKER="<agent> ..." (at start): these agents get a Docker daemon of their own (Docker in Docker, a privileged
# container) instead of the host's, as real machines have; its images stay in the volume flock-fleet-docker-<agent>.
#
# Nodes: redis, agent-1 (4 CPUs, 6 GB, 2 slots), agent-2 (2 CPUs, 4 GB, 1 slot), agent-3 (1 CPU, 3 GB, 1 slot), client,
# and ssh-target: a plain SSH machine (the SSH sandbox's image, sshd on port 2222) for `flock fleet add-machine`.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
state="${FLOCK_FLEET_STATE:-$here/.state}"
out="$repo/sandbox/.out/flock"
image=flock-fleet-node
redis_image=redis:8.0.2-alpine
dind_image=docker:29-dind
redis_port=6390
ui_port=5191
uid="$(id -u)"
gid="$(id -g)"

# name cpus memory slots silo-port gateway-port
# rogue: a certificate from another CA (must not get in); agent-p2: a flock build speaking the next fleet protocol.
agent_spec() {
  case "$1" in
    agent-1) echo "4 6g 2 11111 30001" ;;
    agent-2) echo "2 4g 1 11112 30002" ;;
    agent-3) echo "1 3g 1 11113 30003" ;;
    rogue) echo "1 2g 1 11114 30004" ;;
    agent-p2) echo "1 2g 1 11115 30005" ;;
    *) return 1 ;;
  esac
}

container() { echo "flock-fleet-$1"; }
die() { echo "fleet.sh: $*" >&2; exit 2; }
flock_local() { dotnet "$out/Flock.dll" "$@"; }

write_config() { # name dir slots silo gateway
  local dotnet_line="" transient_line=""
  case " ${FLEET_TRANSIENT:-} " in *" $1 "*) transient_line="
  \"transient\": true," ;; esac
  [ -n "${FLEET_DOTNET:-}" ] && dotnet_line="
  \"dotnet\": \"$FLEET_DOTNET/dotnet\","
  cat > "$2/fleet.json" <<EOF
{
  "clusterId": "sandbox",
  "redis": "127.0.0.1:$redis_port",
  "tlsDir": "$2/tls",
  "advertise": "127.0.0.1",
  "name": "$1",
  "slots": $3,
  "siloPort": $4,
  "gatewayPort": $5,$dotnet_line$transient_line
  "flockHome": "$2/flock-home"
}
EOF
}

setup() {
  echo "publishing flock to $out"
  dotnet publish "$repo/src/Flock" -c Release -o "$out" -v quiet -nologo >/dev/null
  echo "building image $image"
  docker build -q -t "$image" "$here/node" >/dev/null
  docker image inspect "$redis_image" >/dev/null 2>&1 || docker pull -q "$redis_image" >/dev/null

  # Each agent has its own NuGet cache: NuGet's cross-process lock lives in /tmp, which containers do not share.
  mkdir -p "$state"/{shared,results}
  chmod 777 "$state/shared"   # the SSH target's user is not the invoking uid
  if [ ! -f "$state/ca/ca.crt" ]; then
    flock_local fleet init --dir "$state/ca" --cluster-id sandbox >/dev/null
    echo "created the sandbox fleet CA in $state/ca"
  fi
  for n in agent-1 agent-2 agent-3 client redis; do
    mkdir -p "$state/$n/home"
    [ -f "$state/$n/tls/node.crt" ] || flock_local fleet cert "$n" --dir "$state/ca" --out "$state/$n/tls" --san 127.0.0.1 >/dev/null
    echo "$n" > "$state/$n/name"
  done
  for n in agent-1 agent-2 agent-3 agent-p2; do
    mkdir -p "$state/$n/home"
    echo "$n" > "$state/$n/name"
    read -r _ _ slots silo gw < <(agent_spec "$n")
    write_config "$n" "$state/$n" "$slots" "$silo" "$gw"
  done
  [ -f "$state/agent-p2/tls/node.crt" ] || flock_local fleet cert agent-p2 --dir "$state/ca" --out "$state/agent-p2/tls" >/dev/null
  # A machine with a certificate from a CA of its own: the fleet must not let it in.
  if [ ! -f "$state/rogue/tls/node.crt" ]; then
    flock_local fleet init --dir "$state/rogue-ca" --cluster-id sandbox >/dev/null
    flock_local fleet cert rogue --dir "$state/rogue-ca" --out "$state/rogue/tls" --san 127.0.0.1 >/dev/null
  fi
  mkdir -p "$state/rogue/home"; echo rogue > "$state/rogue/name"
  read -r _ _ slots silo gw < <(agent_spec rogue)
  write_config rogue "$state/rogue" "$slots" "$silo" "$gw"
  if [ ! -f "$out-p2/Flock.dll" ] || [ "$out/Flock.dll" -nt "$out-p2/Flock.dll" ]; then
    echo "publishing a next-protocol flock to $out-p2 (version-skew scenario)"
    dotnet publish "$repo/src/Flock" -c Release -o "$out-p2" -p:FleetProtocolNext=true -p:IntermediateOutputPath="$repo/src/Flock/obj/p2/" -v quiet -nologo >/dev/null
  fi
  write_config client "$state/client" 1 0 0
  mkdir -p "$state/redis/data"

  # add-machine: an SSH key for the client, the target trusts it, and a copy of the CA on the client (sandbox only).
  docker build -q -t flock-ssh-node "$repo/sandbox/node" >/dev/null
  mkdir -p "$state/client/home/.ssh" "$state/ssh-target/keys" "$state/ssh-target/home"
  [ -f "$state/client/home/.ssh/id_ed25519" ] || ssh-keygen -q -t ed25519 -N '' -C flock-fleet-sandbox -f "$state/client/home/.ssh/id_ed25519"
  cp "$state/client/home/.ssh/id_ed25519.pub" "$state/ssh-target/keys/id_ed25519.pub"
  rm -rf "$state/client/fleet-ca" && cp -r "$state/ca" "$state/client/fleet-ca"
  cat > "$state/ssh-target/start.sh" <<'SH'
ssh-keygen -A >/dev/null
# dev's home lives at the same path on the host: containers started through the host's Docker (Redis) bind-mount
# paths under it, and the host's daemon resolves them.
H="$(readlink -f "$TARGET_HOME")"
mkdir -p "$H" && chown dev:dev "$H" && usermod -d "$H" dev
install -d -m 700 -o dev -g dev "$H/.ssh"
install -m 600 -o dev -g dev /keys/id_ed25519.pub "$H/.ssh/authorized_keys"
install -d -m 700 -o dev -g dev /home/dev/.ssh
install -m 600 -o dev -g dev /keys/id_ed25519.pub /home/dev/.ssh/authorized_keys
# Let dev use the host's Docker (flock fleet init --store-ssh starts Redis through it).
if [ -S /var/run/docker.sock ]; then
  gid="$(stat -c %g /var/run/docker.sock)"
  g="$(getent group "$gid" | cut -d: -f1)"
  [ -n "$g" ] || { groupadd -g "$gid" dockerhost && g=dockerhost; }
  usermod -aG "$g" dev
fi
echo "sshd on :2222"
exec /usr/sbin/sshd -D -e -p 2222
SH

  # The client's repositories: the SSH sandbox's sample (6 shards), samples/aspire-env (warm environment) and
  # samples/aspire-testing (Aspire.Hosting.Testing: each test class starts its own resources).
  # sandbox/images uses real Testcontainers (scenarios.sh images).
  for r in sample images aspire-env aspire-testing; do
    local src dst="$state/client/work/$r"
    case "$r" in sample|images) src="$repo/sandbox/$r" ;; *) src="$repo/samples/$r" ;; esac
    mkdir -p "$dst"
    rsync -a --delete --exclude bin/ --exclude obj/ --exclude .git/ --exclude .flock/ --exclude run.sh "$src/" "$dst/"
    if [ ! -d "$dst/.git" ]; then
      git -C "$dst" init -q -b main
      git -C "$dst" add -A
      git -C "$dst" -c user.name=sandbox -c user.email=sandbox@localhost commit -qm "$r" >/dev/null
    fi
  done
  # A 12-shard plan (every class twice) for the scenarios that need a run to last a while.
  python3 - "$state/client/work/sample/plan.json" "$state/client/work/sample/plan-12.json" <<'PY'
import json, sys
plan = json.load(open(sys.argv[1]))
plan["shards"] = [dict(s, id=f"{s['id']}-{i}") for i in (1, 2) for s in plan["shards"]]
json.dump(plan, open(sys.argv[2], "w"), indent=2)
PY
  echo "ready: aspire run --project $here/AppHost   (or: fleet.sh start redis agent-1 agent-2 client)"
}

own_docker() { case " ${FLEET_DOCKER:-} " in *" $1 "*) return 0 ;; esac; return 1; }

# A Docker daemon of the agent's own, on Docker's bridge network: the agent (on the host network) reaches its socket
# through a shared volume and published ports at the container's address.
start_docker() { # agent
  local d="flock-fleet-docker-$1"
  docker rm -f "$d" >/dev/null 2>&1 || true
  docker volume create --label flock.fleet=sandbox "$d" >/dev/null
  docker volume create --label flock.fleet=sandbox "$d-run" >/dev/null
  docker run -d --rm --privileged --name "$d" --label flock.fleet=sandbox -v "$d:/var/lib/docker" -v "$d-run:/var/run" \
    "$dind_image" sh -c "rm -f /var/run/docker.pid /var/run/docker.sock; exec dockerd --host unix:///var/run/docker.sock --group $gid" >/dev/null
  for _ in $(seq 60); do docker exec "$d" docker info >/dev/null 2>&1 && return 0; sleep 0.5; done
  die "the Docker daemon of $1 did not start: docker logs $d"
}

docker_args() { # node -> docker run arguments (without the command)
  local n="$1" c
  c="$(container "$n")"
  local common=(--name "$c" --label flock.fleet=sandbox --network host --init)
  case "$n" in
    redis)
      echo "${common[@]}" --user "$uid:$gid" -v "$state/redis/tls:/tls:ro" -v "$state/redis/data:/data" "$redis_image" \
        redis-server --port 0 --tls-port "$redis_port" --bind 127.0.0.1 \
        --tls-cert-file /tls/node.crt --tls-key-file /tls/node.key --tls-ca-cert-file /tls/ca.crt --tls-auth-clients yes \
        --appendonly yes --appendfsync everysec --dir /data
      ;;
    agent-*|rogue)
      read -r cpus mem _ _ _ < <(agent_spec "$n") || die "unknown node $n"
      mem="${FLEET_AGENT_MEMORY:-$mem}"
      local bin="$out"
      [ "$n" = agent-p2 ] && bin="$out-p2"
      local dir="$state/$n" sock_gid d="flock-fleet-docker-$n"
      sock_gid="$(stat -c %g /var/run/docker.sock)"
      local daemon=(-v /var/run/docker.sock:/var/run/docker.sock -e TESTCONTAINERS_HOST_OVERRIDE=localhost)
      own_docker "$n" && daemon=(-v "$d-run:/run/own-docker" -e DOCKER_HOST=unix:///run/own-docker/docker.sock
        -e TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE=/var/run/docker.sock
        -e "TESTCONTAINERS_HOST_OVERRIDE=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$d")")
      # Host PID namespace: PIDs stay unique across agents, which flock's warm-environment cleanup relies on
      # (Aspire labels containers with the PID of the process that created them).
      echo "${common[@]}" --pid host --cpus "$cpus" --memory "$mem" --memory-swap "$mem" \
        --user "$uid:$gid" --group-add "$sock_gid" \
        "${daemon[@]}" \
        -v "$dir:$dir" -v "$state/shared:/shared" -v "$dir/name:/etc/flock-sandbox-name:ro" \
        -v "$bin:/opt/flock:ro" ${FLEET_DOTNET:+-v "$FLEET_DOTNET:$FLEET_DOTNET:ro"} \
        ${FLEET_PLAYWRIGHT:+-v "$FLEET_PLAYWRIGHT:$dir/home/.cache/ms-playwright:ro"} \
        -e "HOME=$dir/home" -e "NUGET_PACKAGES=$dir/nuget" -e "FLOCK_FLEET_FILE=$dir/fleet.json" \
        -e "FLOCK_ORLEANS_LOG=${FLOCK_ORLEANS_LOG:-Warning}" ${FLOCK_AGENT_ORPHAN_SECONDS:+-e "FLOCK_AGENT_ORPHAN_SECONDS=$FLOCK_AGENT_ORPHAN_SECONDS"} \
        "$image" dotnet /opt/flock/Flock.dll agent
      ;;
    client)
      local dir="$state/client"
      echo "${common[@]}" --user "$uid:$gid" \
        -v "$dir:$dir" -v "$out:/opt/flock:ro" -v "$state/shared:/shared" \
        -e "HOME=$dir/home" -e "FLOCK_FLEET_FILE=$dir/fleet.json" -e "XDG_STATE_HOME=$dir/state" \
        -w "$dir/work/sample" "$image" dotnet /opt/flock/Flock.dll ui --port "$ui_port" --lan
      ;;
    ssh-target)
      echo "${common[@]}" -v "$state/ssh-target/keys:/keys:ro" -v "$state/ssh-target:/target:ro" -v "$state/shared:/shared" -v /var/run/docker.sock:/var/run/docker.sock \
        -v "$state/ssh-target/home:$state/ssh-target/home" -e "TARGET_HOME=$state/ssh-target/home" --entrypoint bash flock-ssh-node /target/start.sh
      ;;
    *) die "unknown node $n (redis, agent-1, agent-2, agent-3, client, rogue, agent-p2, ssh-target)" ;;
  esac
}

cmd="${1:-}"; shift || true
case "$cmd" in
  setup) setup ;;
  run)
    n="${1:?node}"
    docker rm -f "$(container "$n")" >/dev/null 2>&1 || true
    # shellcheck disable=SC2046
    exec docker run --rm $(docker_args "$n")
    ;;
  start)
    for n in "$@"; do
      docker rm -f "$(container "$n")" >/dev/null 2>&1 || true
      if own_docker "$n"; then start_docker "$n"; fi
      # shellcheck disable=SC2046
      docker run -d --rm $(docker_args "$n") >/dev/null
      echo "$(date +%T) started $n"
    done
    ;;
  stop)    for n in "$@"; do docker stop -t 60 "$(container "$n")" >/dev/null; echo "$(date +%T) stopped $n"; done ;;
  kill)    for n in "$@"; do docker kill "$(container "$n")" >/dev/null; echo "$(date +%T) killed $n"; done ;;
  pause)   for n in "$@"; do docker pause "$(container "$n")" >/dev/null; echo "$(date +%T) paused $n"; done ;;
  unpause) for n in "$@"; do docker unpause "$(container "$n")" >/dev/null; echo "$(date +%T) unpaused $n"; done ;;
  restart) for n in "$@"; do docker restart -t 60 "$(container "$n")" >/dev/null; echo "$(date +%T) restarted $n"; done ;;
  load)
    n="${1:?agent}"; k="${2:-$(agent_spec "$n" | cut -d' ' -f1)}"
    docker exec -d "$(container "$n")" bash -c "echo \$\$ > /tmp/flock-load.pid; for i in \$(seq $k); do yes > /dev/null & done; wait"
    echo "$(date +%T) loading $k CPU(s) on $n"
    ;;
  unload)
    n="${1:?agent}"
    docker exec "$(container "$n")" bash -c 'p=$(cat /tmp/flock-load.pid 2>/dev/null) && pkill -P "$p" yes; kill "$p" 2>/dev/null; rm -f /tmp/flock-load.pid' || true
    echo "$(date +%T) unloaded $n"
    ;;
  status)
    docker ps -a --filter label=flock.fleet=sandbox --format 'table {{.Names}}\t{{.Status}}'
    docker exec "$(container client)" dotnet /opt/flock/Flock.dll fleet status 2>/dev/null || echo "(client not running)"
    ;;
  fl)
    repo_dir="$state/client/work/${FLOCK_REPO:-sample}"
    rm -f "$state/shared/planted-failure"
    exec docker exec -i -w "$repo_dir" "$(container client)" dotnet /opt/flock/Flock.dll "$@"
    ;;
  logs) docker logs -f "$(container "${1:?node}")" ;;
  down) docker ps -aq --filter label=flock.fleet=sandbox | xargs -r docker rm -f >/dev/null
           docker volume ls -q --filter label=flock.fleet=sandbox | xargs -r docker volume rm >/dev/null; echo "removed the sandbox containers" ;;
  *) sed -n '2,17p' "$0"; exit 2 ;;
esac
