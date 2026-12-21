#!/usr/bin/env bash
# A small fleet on this machine for working on `flock ui` (docs/ui.md): Redis with mutual TLS in one container and three
# agents as plain processes, all on their own ports, so it runs next to the fleet sandbox (sandbox/fleet) without
# touching it. Nothing here reads or writes ~/.config/flock: every process gets its own HOME and fleet.json.
#
#   ui-fleet.sh setup                 publish flock, CA, certificates, configs, the demo repository
#   ui-fleet.sh up                    start Redis and the agents (agent-a 2 slots, agent-b 1, agent-c 1)
#   ui-fleet.sh run [--fail] [args]   flock test --fleet in the demo repository (--fail: one test fails every attempt;
#                                     PLAN=plan-12.json: twelve shards)
#   ui-fleet.sh local [--fail]        flock test --local in the demo repository
#   ui-fleet.sh ui                    flock ui on http://localhost:5280 with this fleet and these runs
#   ui-fleet.sh drain|undrain <agent> flock fleet drain [--off]
#   ui-fleet.sh stop <agent>          stop one agent (it goes offline)
#   ui-fleet.sh start <agent>         start one agent again
#   ui-fleet.sh down                  stop everything; rm -rf sandbox/ui/.state starts over
#
# client/machines.json gives agent-c and a never-seen "desktop" Wake-on-LAN entries; agent-c has its own empty NuGet
# folder, so its first run copies packages from a peer. The demo repository is sandbox/sample with two changes: Payments' planted failure keeps its marker under .state
# (fails on the first attempt, passes on the retry, so every run shows a flaky test), and with --fail one Billing test
# fails on every attempt.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
state="${FLOCK_UI_STATE:-$here/.state}"
out="$state/flock"
redis_port="${FLOCK_UI_REDIS_PORT:-6490}"
client_port="${FLOCK_UI_CLIENT_PORT:-7580}"
ui_port="${FLOCK_UI_PORT:-5280}"
redis_container=flock-ui-redis
agents=(agent-a agent-b agent-c)

die() { echo "ui-fleet.sh: $*" >&2; exit 2; }
flock() { dotnet "$out/Flock.dll" "$@"; }

agent_spec() { # name -> slots silo gateway
  case "$1" in
    agent-a) echo "2 11411 30411" ;;
    agent-b) echo "1 11412 30412" ;;
    agent-c) echo "1 11413 30413" ;;
    *) return 1 ;;
  esac
}

write_config() { # name dir slots silo gateway
  cat > "$2/fleet.json" <<EOF
{
  "clusterId": "uidemo",
  "redis": "127.0.0.1:$redis_port",
  "tlsDir": "$2/tls",
  "advertise": "127.0.0.1",
  "name": "$1",
  "slots": $3,
  "siloPort": $4,
  "gatewayPort": $5,
  "clientPort": $client_port,
  "flockHome": "$2/flock-home"
}
EOF
}

setup() {
  echo "publishing flock to $out"
  dotnet publish "$repo/src/Flock" -c Release -o "$out" -v quiet -nologo >/dev/null
  mkdir -p "$state/shared"
  # .state lies inside this repository, whose global.json picks Microsoft.Testing.Platform; the sample uses VSTest.
  echo '{}' > "$state/global.json"
  [ -f "$state/ca/ca.crt" ] || flock fleet init --dir "$state/ca" --cluster-id uidemo >/dev/null
  for n in "${agents[@]}" client redis; do
    mkdir -p "$state/$n/home"
    [ -f "$state/$n/tls/node.crt" ] || flock fleet cert "$n" --dir "$state/ca" --out "$state/$n/tls" --san 127.0.0.1 >/dev/null
  done
  for n in "${agents[@]}"; do
    read -r slots silo gw < <(agent_spec "$n")
    write_config "$n" "$state/$n" "$slots" "$silo" "$gw"
  done
  write_config client "$state/client" 1 11419 30419
  mkdir -p "$state/redis/data"
  # Wake-on-LAN entries for the fleet view (fake, locally administered MACs; loopback broadcast): agent-c, and a
  # "desktop" the fleet has never seen. SSH to them fails on purpose (the doctor shows that).
  cat > "$state/client/machines.json" <<'EOF'
[
  { "name": "agent-c", "ssh": "ssh://dev@127.0.0.1:1", "mac": "02:00:00:00:00:0c", "broadcast": "127.255.255.255" },
  { "name": "desktop", "ssh": "ssh://dev@127.0.0.1:1", "mac": "02:00:00:00:00:0d", "broadcast": "127.255.255.255" }
]
EOF

  local dst="$state/client/work/sample"
  mkdir -p "$dst"
  rsync -a --delete --exclude bin/ --exclude obj/ --exclude .git/ --exclude .flock/ "$repo/sandbox/sample/" "$dst/"
  sed -i "s|/shared/planted-failure|$state/shared/planted-failure|" "$dst/Sample.Tests/PaymentsTests.cs"
  python3 - "$dst/Sample.Tests/BillingTests.cs" "$state/shared/fail-billing" <<'PY'
import sys
path, marker = sys.argv[1], sys.argv[2]
src = open(path).read()
if "Rejects_an_expired_card" not in src:
    test = f'''
    [Fact]
    public void Rejects_an_expired_card()
    {{
        if (File.Exists("{marker}"))
            Assert.Equal("declined: card expired 2026-11", "approved");
    }}
}}
'''
    src = src.rstrip().rstrip("}") + test
    open(path, "w").write(src)
PY
  # A 12-shard plan (every class twice) for a run that lasts long enough to watch.
  python3 - "$dst/plan.json" "$dst/plan-12.json" <<'PY2'
import json, sys
plan = json.load(open(sys.argv[1]))
plan["shards"] = [dict(s, id=f"{s['id']}-{i}") for i in (1, 2) for s in plan["shards"]]
json.dump(plan, open(sys.argv[2], "w"), indent=2)
PY2
  if [ ! -d "$dst/.git" ]; then
    git -C "$dst" init -q -b main
    git -C "$dst" add -A
    git -C "$dst" -c user.name=sandbox -c user.email=sandbox@localhost commit -qm sample >/dev/null
  else
    git -C "$dst" add -A
    git -C "$dst" -c user.name=sandbox -c user.email=sandbox@localhost commit -qm sample >/dev/null || true
  fi
  echo "ready: $0 up"
}

start_redis() {
  docker rm -f "$redis_container" >/dev/null 2>&1 || true
  docker run -d --name "$redis_container" --label flock.fleet=ui-sandbox --network host --user "$(id -u):$(id -g)" \
    -v "$state/redis/tls:/tls:ro" -v "$state/redis/data:/data" redis:8.0.2-alpine \
    redis-server --port 0 --tls-port "$redis_port" --bind 127.0.0.1 \
    --tls-cert-file /tls/node.crt --tls-key-file /tls/node.key --tls-ca-cert-file /tls/ca.crt --tls-auth-clients yes \
    --appendonly yes --dir /data >/dev/null
}

start_agent() {
  local n="$1" dir="$state/$1"
  agent_spec "$n" >/dev/null || die "unknown agent $n (${agents[*]})"
  if [ -f "$dir/pid" ] && kill -0 "$(cat "$dir/pid")" 2>/dev/null; then echo "$n already running"; return; fi
  echo "$n" > "$dir/name"
  # setsid: the agent outlives this script; its own HOME keeps it away from ~/.config/flock.
  # The shared NuGet cache of the real home, resolved before HOME changes (prefix assignments apply left to right).
  local nuget="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
  # agent-c starts with its own empty NuGet folder: its first run copies the packages from a peer (decision 39).
  [ "$n" = agent-c ] && nuget="$dir/nuget" && mkdir -p "$nuget"
  HOME="$dir/home" NUGET_PACKAGES="$nuget" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    FLOCK_FLEET_FILE="$dir/fleet.json" FLOCK_ORLEANS_LOG=Warning \
    setsid dotnet "$out/Flock.dll" agent >"$dir/agent.log" 2>&1 < /dev/null &
  echo $! > "$dir/pid"
  echo "$n started (pid $!, log $dir/agent.log)"
}

stop_agent() {
  local dir="$state/$1"
  [ -f "$dir/pid" ] || return 0
  kill -INT "$(cat "$dir/pid")" 2>/dev/null || true
  for _ in $(seq 1 50); do kill -0 "$(cat "$dir/pid")" 2>/dev/null || break; sleep 0.2; done
  kill -KILL "$(cat "$dir/pid")" 2>/dev/null || true
  rm -f "$dir/pid"
  echo "$1 stopped"
}

client_env() {
  export HOME="$state/client/home" FLOCK_FLEET_FILE="$state/client/fleet.json" XDG_STATE_HOME="$state/client/state"
  export NUGET_PACKAGES="${NUGET_PACKAGES:-$(getent passwd "$(id -u)" | cut -d: -f6)/.nuget/packages}" DOTNET_CLI_TELEMETRY_OPTOUT=1
}

run_test() { # mode args...
  local mode="$1"; shift
  rm -f "$state/shared/planted-failure" "$state/shared/fail-billing"
  if [ "${1:-}" = --fail ]; then touch "$state/shared/fail-billing"; shift; fi
  client_env
  cd "$state/client/work/sample"
  flock test "$mode" --plan "${PLAN:-plan.json}" "$@" || true
}

[ -d "$out" ] || [ "${1:-}" = setup ] || die "run $0 setup first"
cmd="${1:-}"; shift || true
case "$cmd" in
  setup) setup ;;
  up) start_redis; for n in "${agents[@]}"; do start_agent "$n"; done ;;
  start) start_agent "${1:?agent}" ;;
  stop) stop_agent "${1:?agent}" ;;
  drain) client_env; flock fleet drain "${1:?agent}" ;;
  undrain) client_env; flock fleet drain "${1:?agent}" --off ;;
  run) run_test --fleet "$@" ;;
  local) run_test --local "$@" ;;
  ui) client_env; cd "$state/client/work/sample"; exec dotnet "$out/Flock.dll" ui --port "$ui_port" ;;
  status) client_env; flock fleet status ;;
  down) for n in "${agents[@]}"; do stop_agent "$n"; done; docker rm -f "$redis_container" >/dev/null 2>&1 || true ;;
  *) sed -n '2,20p' "$0"; exit 2 ;;
esac
