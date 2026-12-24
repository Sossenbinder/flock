#!/usr/bin/env bash
# Repeatable fleet scenarios on the sandbox (sandbox/fleet/README.md). Each writes .state/results/<scenario>.log (the
# client's output, plus the node actions with their times) and prints a summary computed from the run's events.jsonl.
#
#   scenarios.sh <scenario>...   normal join peers network peercache images wake kill kill-coordinator placement warm-env transfer redis-restart pause churn mismatch auto concurrent samename firstrun update push doctor tools (after bare or firstrun)
#   scenarios.sh all
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
F="$here/fleet.sh"
state="${FLOCK_FLEET_STATE:-$here/.state}"
results="$state/results"
mkdir -p "$results"

now() { date +%Y-%m-%dT%H:%M:%S.%N%:z; }
say() { echo "$(date +%T) $*" | tee -a "$log"; }
running() { [ "$(docker inspect -f '{{.State.Running}}' "flock-fleet-$1" 2>/dev/null)" = true ]; }
paused() { [ "$(docker inspect -f '{{.State.Paused}}' "flock-fleet-$1" 2>/dev/null)" = true ]; }

ensure() { # nodes that must be up (and unpaused, unloaded)
  local started=0
  for n in "$@"; do
    if paused "$n"; then "$F" unpause "$n" >/dev/null; fi
    if ! running "$n"; then "$F" start "$n" >/dev/null; started=1; fi
  done
  [ "$started" = 1 ] && sleep 12
  for n in agent-1 agent-2 agent-3; do running "$n" && "$F" unload "$n" >/dev/null 2>&1 || true; done
}

ensure_down() { for n in "$@"; do running "$n" && "$F" stop "$n" >/dev/null || true; done; }

declare -a marks
mark() { marks+=(--mark "$1=$(now)"); say "action: $1"; }

start_run() { # plan [repo]
  marks=()
  # One run at a time: a client left over from an interrupted scenario would share the agents.
  docker exec flock-fleet-client pkill -f "Flock.dll test" >/dev/null 2>&1 || true
  : > "$log.client"
  FLOCK_REPO="${2:-sample}" "$F" fl test --plan "$1" --fleet >> "$log.client" 2>&1 &
  run_pid=$!
}

wait_for() { # regex timeout-seconds
  local deadline=$((SECONDS + $2))
  until grep -qE "$1" "$log.client"; do
    [ $SECONDS -gt "$deadline" ] && { say "timed out waiting for: $1"; return 1; }
    sleep 0.5
  done
}

finish_run() {
  local rc=0
  wait "$run_pid" || rc=$?
  cat "$log.client" >> "$log"
  local id
  id="$(sed -n 's/.*(run \([0-9a-f-]*\)).*/\1/p' "$log.client" | head -1)"
  say "flock test exited $rc (run $id)"
  python3 "$here/analyze.py" "$state/client/state/flock/runs/$id/events.jsonl" "${marks[@]}" | tee -a "$log"
  last_run="$id"
}

begin() {
  log="$results/$1.log"
  : > "$log"
  echo "=== $1 ($(date '+%F %T'))" | tee -a "$log"
}

# ---------------------------------------------------------------------------------------------------------------

scenario_normal() {
  begin normal
  ensure redis client agent-1 agent-2 agent-3
  start_run plan.json
  finish_run
}

scenario_join() {
  begin join
  ensure redis client agent-1 agent-2
  ensure_down agent-3
  start_run plan-12.json
  wait_for "started" 120
  sleep 5
  mark "start agent-3"
  "$F" start agent-3 | tee -a "$log"
  finish_run
}

redis_bytes() { # Redis' own counters: bytes in plus out since it started
  docker exec flock-fleet-redis redis-cli --tls --cacert /tls/ca.crt --cert /tls/node.crt --key /tls/node.key -p 6390 INFO stats 2>/dev/null \
    | tr -d '\r' | awk -F: '/^total_net_(input|output)_bytes/ { s += $2 } END { print s + 0 }'
}

scenario_network() {
  # Where a run's network time and bytes go, per machine: cold (empty content stores and worktrees; with
  # NETWORK_COLD_NUGET=1 also empty NuGet folders), warm (nothing changed) and daily (one line changed).
  # NETWORK_REPO=sample (default) or next (its .flock.json plan; start agents with FLEET_DOTNET, FLEET_AGENT_MEMORY and
  # FLEET_PLAYWRIGHT as in docs/history/fleet-rounds.md); NETWORK_AGENTS (default "agent-1 agent-2 agent-3"); NETWORK_PHASES (default
  # "cold warm daily").
  local repo="${NETWORK_REPO:-sample}" agents="${NETWORK_AGENTS:-agent-1 agent-2 agent-3}" dir args=() n phase r0 t0 file
  case "$repo" in sample) dir=FlockSample; args=(--plan plan.json); file=Sample.Tests/AccountsTests.cs ;;
                  next) dir=NEXTtrial; file=src/tests/Cloud.Tests/AssemblyInfo.cs ;; *) say "unknown repo $repo"; return 1 ;; esac
  begin "network-$repo"
  local work="$state/client/work/$repo"
  ensure redis client
  for n in agent-1 agent-2 agent-3; do case " $agents " in *" $n "*) ;; *) ensure_down "$n" ;; esac; done
  for phase in ${NETWORK_PHASES:-cold warm daily}; do
    if [ "$phase" = cold ]; then
      for n in $agents; do
        running "$n" && "$F" stop "$n" >/dev/null
        rm -rf "$state/$n/flock-home/$dir" "$state/$n/flock-home/store"
        if [ "${NETWORK_COLD_NUGET:-0}" = 1 ]; then rm -rf "$state/$n/nuget.old"; [ -d "$state/$n/nuget" ] && mv "$state/$n/nuget" "$state/$n/nuget.old"; fi
        "$F" start "$n" >/dev/null
      done
      sleep 15
    fi
    [ "$phase" = daily ] && echo "// network scenario $(date +%s)" >> "$work/$file"
    r0="$(redis_bytes)"; t0=$SECONDS
    say "$phase run"
    FLOCK_REPO="$repo" "$F" fl test "${args[@]}" > "$log.$phase" 2>&1 || true
    say "$phase: wall $((SECONDS - t0)) s, Redis $(( ($(redis_bytes) - r0) / 1024 )) KiB in+out"
    grep -E "snapshot:|\] code:|git fetch|git push|prepared:|cluster traffic|code transfer|built .*Tests|environment .*(started|reused)|PASSED|FAILED" "$log.$phase" | tee -a "$log"
  done
  git -C "$work" checkout -q -- "$file"
  for n in $agents; do rm -rf "$state/$n/nuget.old"; done
}

scenario_peercache() {
  # NuGet packages and Playwright browsers from a peer. Run 1: agent-1 alone builds NEXT (it then offers its packages).
  # Run 2: agent-2 joins with an empty NuGet folder and no Playwright browser (started without FLEET_PLAYWRIGHT): it
  # copies the packages from agent-1 before restore, and the browser after its build, instead of downloading them.
  # Start agent-1 with FLEET_DOTNET, FLEET_AGENT_MEMORY and FLEET_PLAYWRIGHT set (docs/history/fleet-rounds.md, "NEXT on the simulated cluster").
  begin peercache
  local repo="${NETWORK_REPO:-next}" args=() t0
  [ "$repo" = sample ] && args=(--plan plan.json)
  ensure redis client agent-1
  ensure_down agent-2 agent-3
  if [ "${PEERCACHE_SKIP_RUN1:-0}" != 1 ]; then # PEERCACHE_SKIP_RUN1=1: agent-1 offers them already
    say "run 1: agent-1 alone (records and offers ${repo}'s packages)"
    FLOCK_REPO="$repo" "$F" fl test "${args[@]}" > "$log.1" 2>&1 || true
    grep -E "prepared:|PASSED|FAILED" "$log.1" | tee -a "$log"
    docker logs --since 20m flock-fleet-agent-1 2>&1 | grep -E "NuGet: offering" | tail -1 | tee -a "$log"
  fi
  # A new machine: nothing of the repository, no packages, no browsers, an empty content store.
  local dir=NEXTtrial; [ "$repo" = sample ] && dir=FlockSample
  rm -rf "$state/agent-2/nuget" "$state/agent-2/home/.cache/ms-playwright" "$state/agent-2/flock-home/store" "$state/agent-2/flock-home/$dir"
  say "agent-2: empty NuGet folder, content store and worktrees, no Playwright browsers"
  FLEET_PLAYWRIGHT= "$F" start agent-2 >/dev/null
  sleep 15
  say "run 2: agent-1 and agent-2"
  t0=$SECONDS
  FLOCK_REPO="$repo" "$F" fl test "${args[@]}" > "$log.2" 2>&1 || true
  say "run 2: wall $((SECONDS - t0)) s"
  grep -E "\] code:|prepared:|built src/|copied from|installed without root|PASSED|FAILED" "$log.2" | tee -a "$log"
  docker logs --since 30m flock-fleet-agent-2 2>&1 | grep -E "NuGet:|copied from" | tail -4 | tee -a "$log"
}

scenario_images() {
  # Docker images from a peer, between two machines with a Docker daemon each (FLEET_DOCKER). Run 1: agent-1 alone pulls
  # what the tests need and notes it. Run 2: agent-2 with an empty Docker copies it from agent-1 while it builds; its own
  # daemon must not have pulled anything. Run 3: agent-2 alone runs every test on the copied images.
  begin images
  export FLEET_DOCKER="agent-1 agent-2"
  local t0 a since pulled
  ensure redis client
  ensure_down agent-1 agent-2 agent-3
  for a in 1 2; do
    docker rm -f "flock-fleet-docker-agent-$a" >/dev/null 2>&1 || true
    docker volume rm "flock-fleet-docker-agent-$a" >/dev/null 2>&1 || true
    rm -rf "$state/agent-$a/flock-home/store/images"
  done
  rm -rf "$state/agent-2/flock-home/FlockImages"
  say "agent-1 and agent-2: an empty Docker daemon each"
  since="$(date +%s)"
  "$F" start agent-1 >/dev/null; joined agent-1
  t0=$SECONDS
  FLOCK_REPO=images "$F" fl test --plan plan.json > "$log.1" 2>&1 || true
  say "run 1, agent-1 alone: wall $((SECONDS - t0)) s"
  grep -E "prepared:|environment|passed|PASSED|FAILED" "$log.1" | tee -a "$log"
  "$F" start agent-2 >/dev/null; joined agent-2
  t0=$SECONDS
  FLOCK_REPO=images "$F" fl test --plan plan.json > "$log.2" 2>&1 || true
  say "run 2, with agent-2 new: wall $((SECONDS - t0)) s"
  grep -E "prepared:|environment|passed|PASSED|FAILED" "$log.2" | tee -a "$log"
  docker logs flock-fleet-agent-2 2>&1 | grep "Docker image" | tee -a "$log" || true
  ensure_down agent-1
  t0=$SECONDS
  FLOCK_REPO=images "$F" fl test --plan plan.json > "$log.3" 2>&1 || true
  say "run 3, agent-2 alone: wall $((SECONDS - t0)) s"
  grep -E "prepared:|passed|PASSED|FAILED" "$log.3" | tee -a "$log"
  for a in 1 2; do
    pulled="$(docker exec "flock-fleet-docker-agent-$a" docker events --since "$since" --until "$(date +%s)" --filter type=image --filter event=pull --format '{{.Actor.ID}}' | tr '\n' ' ')"
    say "agent-$a pulled from the registry: ${pulled:-nothing}"
  done
  docker exec flock-fleet-docker-agent-2 docker images | tee -a "$log"
  ensure_down agent-1 agent-2
  docker rm -f flock-fleet-docker-agent-{1,2} >/dev/null 2>&1 || true
  sleep 1
  docker volume rm flock-fleet-docker-agent-{1,2} flock-fleet-docker-agent-{1,2}-run >/dev/null || true
  unset FLEET_DOCKER
}

joined() { # agent: wait until it is in the fleet
  for _ in $(seq 60); do docker logs "flock-fleet-$1" 2>&1 | grep -q "is in the fleet" && sleep 3 && return 0; sleep 0.5; done
  say "$1 did not join"
}

scenario_wake() {
  # flock fleet wake against a machines.json entry with a MAC: a UDP listener on this host sees the magic packet. (The
  # sandbox's machines are containers: nothing here sleeps, so this checks the packet, not a wake-up.)
  begin wake
  ensure redis client
  local dir="$state/client/wake" port=40009
  rm -rf "$dir"; mkdir -p "$dir"
  cp "$state/client/fleet.json" "$dir/fleet.json"
  printf '[{"name":"sleeper","ssh":"dev@192.0.2.9","mac":"aa:bb:cc:01:02:03","broadcast":"127.0.0.1"}]\n' > "$dir/machines.json"
  python3 - "$port" > "$log.packet" <<'PY' &
import socket, sys
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.bind(("127.0.0.1", int(sys.argv[1])))
s.settimeout(20)
data, _ = s.recvfrom(1024)
print(len(data), data[:6].hex(), data[6:12].hex(), "x16" if data[6:] == data[6:12] * 16 else "bad")
PY
  local listener=$!
  sleep 1
  "$F" fl fleet wake sleeper --port "$port" --fleet-file "$dir/fleet.json" 2>&1 | tee -a "$log"
  wait "$listener" || true
  say "packet: $(cat "$log.packet")"
}

scenario_peers() {
  begin peers
  # A machine that joins late with an empty store gets the run's code from the machines already in it, not from the
  # client; the client sends only the manifest and what nobody has. One uncommitted change makes a blob nobody has.
  ensure redis client agent-1 agent-2
  ensure_down agent-3
  rm -rf "$state/agent-3/flock-home/store" "$state/agent-3/flock-home/FlockSample"
  local work="$state/client/work/sample"
  echo "// peers $(date +%s)" >> "$work/Sample.Tests/AccountsTests.cs"
  start_run plan-12.json
  wait_for "started" 120
  mark "start agent-3 (empty store)"
  "$F" start agent-3 | tee -a "$log"
  finish_run
  git -C "$work" checkout -q -- Sample.Tests/AccountsTests.cs
  grep -hE "\] code:|code transfer:" "$log" | tee -a "$log.summary"
  docker logs --since 5m flock-fleet-agent-3 2>&1 | grep -E "wt-[0-9]:" | tail -2 | tee -a "$log"
}

scenario_kill() {
  begin kill
  ensure redis client agent-1 agent-2 agent-3
  start_run plan-12.json
  wait_for "\[agent-2\] .* started" 120
  sleep 4
  mark "kill agent-2"
  "$F" kill agent-2 | tee -a "$log"
  finish_run
  "$F" start agent-2 >/dev/null
}

scenario_kill_coordinator() {
  begin kill-coordinator
  ensure redis client agent-1 agent-2 agent-3
  start_run plan-12.json
  wait_for "run coordinator on" 60
  local victim
  victim="$(sed -n 's/.*run coordinator on \([a-z0-9-]*\).*/\1/p' "$log.client" | head -1)"
  say "the run grain is on $victim"
  wait_for "\[$victim\] .* started" 120
  sleep 4
  mark "kill $victim"
  "$F" kill "$victim" | tee -a "$log"
  finish_run
  "$F" start "$victim" >/dev/null
}

scenario_placement() {
  begin placement
  ensure redis client agent-1 agent-2 agent-3
  say "baseline: no load"
  start_run plan-12.json
  finish_run
  local baseline="$last_run"
  "$F" load agent-1 | tee -a "$log"
  sleep 12
  say "agent-1 loaded with 4 busy loops on its 4 CPUs"
  start_run plan-12.json
  finish_run
  "$F" unload agent-1 | tee -a "$log"
  grep -h "deferring" "$log" || true
  docker logs flock-fleet-agent-1 2>&1 | grep -E "took .* after deferring" | tail -n 10 | tee -a "$log" || true
  say "baseline run $baseline, loaded run $last_run"
}

scenario_warm_env() {
  begin warm-env
  ensure redis client agent-1 agent-2 agent-3
  say "first run: each agent starts its environment (or reuses one from an earlier session)"
  start_run plan.json aspire-env
  finish_run
  say "second run: each agent reuses its warm environment"
  start_run plan.json aspire-env
  finish_run
  docker ps --filter name=flock-sample-postgres --format '{{.Names}} {{.Status}}' | tee -a "$log"
}

scenario_transfer() {
  begin transfer
  ensure redis client agent-1 agent-2 agent-3
  local work="$state/client/work/sample"
  if [ ! -d "$work/payload" ]; then
    say "adding ~4 MB of generated sources to the client's sample repository (committed)"
    mkdir -p "$work/payload"
    python3 - "$work/payload" <<'PY'
import os, random, sys
random.seed(7)
words = "alpha beta gamma delta shard queue silo grain machine agent fetch delta pack object tree blob".split()
for i in range(400):
    with open(os.path.join(sys.argv[1], f"Generated{i:03}.cs"), "w") as f:
        f.write(f"namespace Payload;\n\npublic static class Generated{i:03}\n{{\n")
        for j in range(120):
            f.write(f"    public const string S{j} = \"{' '.join(random.choice(words) for _ in range(8))} {random.random()}\";\n")
        f.write("}\n")
PY
    git -C "$work" add -A && git -C "$work" -c user.name=sandbox -c user.email=sandbox@localhost commit -q --allow-empty -m "payload"
  fi
  du -sh "$work/.git" | tee -a "$log"
  say "emptying every agent's content store and worktrees, so the first run starts from nothing"
  for n in agent-1 agent-2 agent-3; do rm -rf "$state/$n/flock-home/FlockSample" "$state/$n/flock-home/store"; done
  "$F" restart agent-1 agent-2 agent-3 >/dev/null; sleep 15
  say "run 1: empty stores (each file should leave the client once; the other agents copy from the first)"
  start_run plan.json
  finish_run
  say "run 2: one line changed in one file (uncommitted; flock snapshots the working tree)"
  echo "// changed $(date +%s)" >> "$work/payload/Generated007.cs"
  start_run plan.json
  finish_run
  say "run 3: nothing changed"
  start_run plan.json
  finish_run
  git -C "$work" checkout -q -- payload
  grep -hE "snapshot:|\] code:|code transfer:|wt-[0-9]:" "$log" | tee -a "$log.summary"
}

scenario_redis_restart() {
  begin redis-restart
  ensure redis client agent-1 agent-2 agent-3
  start_run plan-12.json
  wait_for "started" 120
  sleep 6
  mark "restart redis"
  "$F" restart redis | tee -a "$log"
  finish_run
  docker logs flock-fleet-redis 2>&1 | grep -iE "AOF|loaded|Ready" | tail -n 4 | tee -a "$log"
}

scenario_pause() {
  begin pause
  ensure redis client agent-1 agent-2 agent-3
  start_run plan-12.json
  wait_for "\[agent-2\] .* started" 120
  sleep 3
  mark "pause agent-2"
  "$F" pause agent-2 | tee -a "$log"
  sleep 40
  mark "unpause agent-2"
  "$F" unpause agent-2 | tee -a "$log"
  finish_run
  sleep 10
  docker logs flock-fleet-agent-2 2>&1 | grep -E "fatal|rejoining|generation|withdrew|in the fleet as" | tail -n 8 | tee -a "$log"
}

scenario_churn() {
  begin churn
  ensure redis client agent-1 agent-2
  ensure_down agent-3
  start_run plan-12.json
  wait_for "started" 120
  mark "start agent-3"; "$F" start agent-3 | tee -a "$log"; sleep 14
  mark "stop agent-3"; "$F" stop agent-3 | tee -a "$log"; sleep 2
  mark "start agent-3 again"; "$F" start agent-3 | tee -a "$log"; sleep 14
  mark "kill agent-3"; "$F" kill agent-3 | tee -a "$log"; sleep 2
  mark "start agent-3 a third time"; "$F" start agent-3 | tee -a "$log"
  finish_run
}

scenario_mismatch() {
  begin mismatch
  ensure redis client agent-1 agent-2 agent-3
  mark "start rogue (certificate from another CA)"
  "$F" start rogue | tee -a "$log"
  mark "start agent-p2 (the next fleet protocol)"
  "$F" start agent-p2 | tee -a "$log"
  sleep 25
  say "rogue's log:"
  docker logs flock-fleet-rogue 2>&1 | grep -vE "^\s*at " | tail -n 4 | tee -a "$log"
  say "agent-p2's log:"
  docker logs flock-fleet-agent-p2 2>&1 | tail -n 3 | tee -a "$log"
  say "the fleet as the client (protocol 1) sees it:"
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet status 2>&1 | tee -a "$log"
  start_run plan.json
  finish_run
  "$F" kill rogue agent-p2 >/dev/null 2>&1 || true
}

scenario_ssh_compare() {
  begin ssh-compare
  ensure redis client agent-1 agent-2 agent-3
  local work="$state/client/work/sample" dir="$state/client"
  echo '[ { "name": "client-local", "slots": 2 } ]' > "$dir/hosts-local.json"
  say "SSH mode (the client machine as the only host, 2 slots)"
  rm -f "$state/shared/planted-failure"
  docker exec -w "$work" flock-fleet-client dotnet /opt/flock/Flock.dll test --plan plan.json --json --hosts-file "$dir/hosts-local.json" \
    > "$results/ssh-compare.ssh.json" 2>> "$log" || true
  say "fleet mode (3 agents)"
  rm -f "$state/shared/planted-failure"
  docker exec -w "$work" flock-fleet-client dotnet /opt/flock/Flock.dll test --plan plan.json --json --fleet \
    > "$results/ssh-compare.fleet.json" 2>> "$log" || true
  python3 - "$results/ssh-compare.ssh.json" "$results/ssh-compare.fleet.json" <<'PY' | tee -a "$log"
import json, sys
ssh, fleet = (json.load(open(p)) for p in sys.argv[1:3])
def rows(s):
    return {x["id"]: (x["passed"], x["failed"], x["skipped"], x["flaky"], x["outcome"]) for x in s["shards"]}
a, b = rows(ssh), rows(fleet)
print(f"{'shard':<24} {'ssh (p/f/s/flaky outcome)':<26} {'fleet (p/f/s/flaky outcome)':<26} same")
for k in sorted(a):
    print(f"{k:<24} {str(a[k]):<26} {str(b.get(k)):<26} {a[k] == b.get(k)}")
print("identical per-shard results:", a == b, "| exit codes:", ssh.get("exitCode"), fleet.get("exitCode"))
PY
}

scenario_drain() {
  begin drain
  ensure redis client agent-1 agent-2 agent-3
  start_run plan-12.json
  wait_for "\[agent-1\] .* started" 120
  sleep 3
  mark "drain agent-1"
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet drain agent-1 2>&1 | tee -a "$log"
  finish_run
  # Any silo that stops ends the grains it listed in the directory, agent-1's among them; and agent-1 itself restarts.
  local a rc=0
  for a in agent-2 agent-3 agent-1; do
    mark "restart $a"
    docker restart -t 30 "flock-fleet-$a" >/dev/null && joined "$a"
    sleep 6
    docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet status 2>&1 | tee -a "$log" | grep -E "^agent-1 .*draining" || rc=1
  done
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet drain agent-1 --off 2>&1 | tee -a "$log"
  [ "$rc" = 0 ] || { say "agent-1 went back to work by itself"; return 1; }
}

scenario_add_machine() {
  begin add-machine
  ensure redis client agent-1
  docker rm -f flock-fleet-ssh-target >/dev/null 2>&1 || true
  "$F" start ssh-target | tee -a "$log"
  sleep 3
  docker exec flock-fleet-client bash -c 'ssh-keyscan -p 2222 127.0.0.1 > "$HOME/.ssh/known_hosts" 2>/dev/null'
  # The store is on loopback here (host network), so --redis has to be explicit.
  local add=(docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet add-machine target --ssh ssh://dev@127.0.0.1:2222
    --dir "$state/client/fleet-ca" --join-wait 60)
  local t0=$SECONDS
  say "add-machine, first time"
  "${add[@]}" --advertise 127.0.0.1 --silo-port 11131 --gateway-port 30031 --slots 2 --redis 127.0.0.1:6390 2>&1 | tee -a "$log" && rc=0 || rc=$?
  say "exit $rc after $((SECONDS - t0)) s"
  t0=$SECONDS
  say "add-machine again without the options (must keep them and change nothing that is right)"
  "${add[@]}" 2>&1 | tee -a "$log" && rc=0 || rc=$?
  say "exit $rc after $((SECONDS - t0)) s"
  say "its fleet.json: $(docker exec flock-fleet-ssh-target cat "$state/ssh-target/home/.config/flock/fleet.json" | grep -E '"(siloPort|gatewayPort|slots|advertise|redis)"' | tr -d ' \n')"
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet status 2>&1 | tee -a "$log"
  say "the sample plan on the new machine alone"
  marks=()
  : > "$log.client"
  docker exec flock-fleet-client pkill -f "Flock.dll test" >/dev/null 2>&1 || true
  rm -f "$state/shared/planted-failure"
  docker exec -w "$state/client/work/sample" flock-fleet-client dotnet /opt/flock/Flock.dll test --plan plan.json --fleet --host target >> "$log.client" 2>&1 &
  run_pid=$!
  finish_run
}

coordinators() { # run ids... -> the host each run's coordinator started on
  for id in "$@"; do
    python3 -c "import json,sys; print(next((json.loads(l)['host'] for l in open(sys.argv[1]) if '\"coordinatorActivated\"' in l), '?'))" \
      "$state/client/state/flock/runs/$id/events.jsonl"
  done | sort | uniq -c | tr '\n' ' '
}

scenario_transient() {
  begin transient
  local ids=()
  for phase in plain transient; do
    if [ "$phase" = transient ]; then FLEET_TRANSIENT=agent-3 "$F" setup >/dev/null 2>&1; else "$F" setup >/dev/null 2>&1; fi
    grep -h '"transient"' "$state/agent-3/fleet.json" | tee -a "$log" || say "agent-3 is not transient"
    "$F" start agent-1 agent-2 agent-3 >/dev/null
    sleep 14
    "$F" load agent-1 2 | tee -a "$log"; "$F" load agent-2 1 | tee -a "$log"
    sleep 10
    ids=()
    for i in 1 2 3 4; do
      start_run plan.json
      finish_run > /dev/null
      ids+=("$last_run")
    done
    say "$phase: agent-1 and agent-2 half loaded, agent-3 idle; coordinators of 4 runs: $(coordinators "${ids[@]}")"
  done
  say "agent-3 transient: kill it while it runs a shard"
  start_run plan-12.json
  wait_for "\[agent-3\] .* started" 120
  sleep 3
  mark "kill agent-3 (transient)"
  "$F" kill agent-3 | tee -a "$log"
  finish_run
  say "coordinator moves in that run: $(grep -c 'coordinatorActivated' "$state/client/state/flock/runs/$last_run/events.jsonl") activation event(s)"
  "$F" unload agent-1 >/dev/null; "$F" unload agent-2 >/dev/null
  "$F" setup >/dev/null 2>&1
  "$F" start agent-1 agent-2 agent-3 >/dev/null
}

scenario_diagnostics() {
  begin diagnostics
  ensure redis client
  "$F" stop agent-1 agent-2 agent-3 >/dev/null 2>&1 || true
  "$F" start agent-p2 | tee -a "$log"
  sleep 15
  say "only an agent of another protocol is online: fleet status, then flock test"
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet status 2>&1 | tee -a "$log" || true
  rm -f "$state/shared/planted-failure"
  docker exec -w "$state/client/work/sample" flock-fleet-client dotnet /opt/flock/Flock.dll test --plan plan.json --fleet --agent-wait 20 2>&1 \
    | grep -E "waiting|warning|flock:|no agent" | tee -a "$log" || true
  say "a store that is not there"
  sed 's/"redis": "127.0.0.1:6390"/"redis": "127.0.0.1:6399"/' "$state/client/fleet.json" > "$state/client/fleet-wrong-redis.json"
  docker exec flock-fleet-client dotnet /opt/flock/Flock.dll fleet status --fleet-file "$state/client/fleet-wrong-redis.json" 2>&1 | grep -v "^\s*at " | tail -n 3 | tee -a "$log" || true
  say "a certificate from another CA"
  dotnet "$here/../.out/flock/Flock.dll" fleet status --fleet-file "$state/rogue/fleet.json" 2>&1 | grep -v "^\s*at " | tail -n 3 | tee -a "$log" || true
  "$F" kill agent-p2 >/dev/null 2>&1 || true
  "$F" start agent-1 agent-2 agent-3 >/dev/null
}

scenario_bootstrap() {
  begin bootstrap
  # A fresh "laptop" (its own HOME in the client container) sets up a fleet of its own with two commands: init puts the
  # CA, its certificate and fleet.json in place and starts Redis on the SSH target; add-machine makes the target an agent.
  ensure client
  docker rm -f flock-fleet-ssh-target flock-redis >/dev/null 2>&1 || true
  "$F" start ssh-target | tee -a "$log"
  sleep 3
  docker exec flock-fleet-client bash -c 'ssh-keyscan -p 2222 127.0.0.1 > "$HOME/.ssh/known_hosts" 2>/dev/null'
  local b="$state/client/boot-home"
  rm -rf "$b" && mkdir -p "$b"
  local as=(docker exec -e "HOME=$b" -e "FLOCK_FLEET_FILE=$b/.config/flock/fleet.json" flock-fleet-client dotnet /opt/flock/Flock.dll)
  local t0=$SECONDS
  say "1. flock fleet init --advertise --store-ssh"
  "${as[@]}" fleet init --dir "$b/ca" --cluster-id boot --advertise 127.0.0.1 --name laptop --store-ssh ssh://dev@127.0.0.1:2222 --store-port 6391 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
  t0=$SECONDS
  say "2. flock fleet add-machine"
  "${as[@]}" fleet add-machine target --ssh ssh://dev@127.0.0.1:2222 --advertise 127.0.0.1 --silo-port 11141 --gateway-port 30041 --redis 127.0.0.1:6391 --dir "$b/ca" 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
  "${as[@]}" fleet status 2>&1 | tee -a "$log" || true
  say "init again without --cluster-id and --name (nothing changes; Redis is left running)"
  "${as[@]}" fleet init --dir "$b/ca" --advertise 127.0.0.1 --store-ssh ssh://dev@127.0.0.1:2222 --store-port 6391 2>&1 | tee -a "$log" || true
  say "init with another --cluster-id (must be refused)"
  "${as[@]}" fleet init --dir "$b/ca" --cluster-id other --advertise 127.0.0.1 2>&1 | tee -a "$log" || true
  say "a run on the new fleet"
  rm -f "$state/shared/planted-failure"
  docker exec -e "HOME=$b" -e "FLOCK_FLEET_FILE=$b/.config/flock/fleet.json" -w "$state/client/work/sample" flock-fleet-client \
    dotnet /opt/flock/Flock.dll test --plan plan.json --fleet 2>&1 | grep -E "fleet boot|joins|\] code:|PASSED|FAILED" | tee -a "$log" || true
  docker rm -f flock-fleet-ssh-target flock-redis >/dev/null 2>&1 || true
}

bare_start_script() { # dir: the sshd entrypoint of a bare machine
  cat > "$1/start.sh" <<'SH'
ssh-keygen -A >/dev/null
H="$(readlink -f "$TARGET_HOME")"
mkdir -p "$H" && chown dev:dev "$H" && usermod -d "$H" dev
install -d -m 700 -o dev -g dev "$H/.ssh"
install -m 600 -o dev -g dev /keys/id_ed25519.pub "$H/.ssh/authorized_keys"
if [ -S /var/run/docker.sock ]; then
  gid="$(stat -c %g /var/run/docker.sock)"; g="$(getent group "$gid" | cut -d: -f1)"
  [ -n "$g" ] || { groupadd -g "$gid" dockerhost && g=dockerhost; }
  usermod -aG "$g" dev
fi
exec /usr/sbin/sshd -D -e -p "$SSHD_PORT"
SH
}

scenario_bare() {
  begin bare
  # The owner's steps (docs/fleet.md, "Set up") from nothing: two bare Ubuntu machines (sshd, git, curl and the
  # Docker CLI; no .NET, no ICU) as "server" (Redis and an agent) and "desktop" (transient agent), and a fresh "laptop"
  # HOME in the client container with flock installed as a .NET tool. Ports differ from the defaults only because every
  # sandbox machine shares the host's network.
  ensure client
  local repo r="$state/bare" lap="$state/client/bare-laptop"
  repo="$(cd "$here/../.." && pwd)"
  docker build -q -t flock-bare-node "$here/bare" >/dev/null
  docker rm -f flock-fleet-bare-server flock-fleet-bare-desktop flock-redis >/dev/null 2>&1 || true
  docker run --rm -v "$state:/s" alpine rm -rf /s/bare /s/client/bare-laptop >/dev/null 2>&1 || true
  mkdir -p "$r/server-home" "$r/desktop-home" "$r/keys" "$lap"
  cp "$state/client/home/.ssh/id_ed25519.pub" "$r/keys/"
  bare_start_script "$r"
  local m n p
  for m in server:2223 desktop:2224; do
    n="${m%%:*}"; p="${m##*:}"
    # Host PID namespace, as for the agents: Aspire's DCP deletes session networks whose creator PID it cannot see,
    # so two machines with their own PID namespaces on one Docker daemon delete each other's networks.
    docker run -d --name "flock-fleet-bare-$n" --label flock.fleet=sandbox --network host --pid host --init -v "$r/keys:/keys:ro" -v "$r:/r:ro" \
      -v "$state/shared:/shared" -v /var/run/docker.sock:/var/run/docker.sock -v "$r/$n-home:$r/$n-home" \
      -e "TARGET_HOME=$r/$n-home" -e "SSHD_PORT=$p" --entrypoint bash flock-bare-node /r/start.sh >/dev/null
  done
  sleep 2
  docker exec flock-fleet-client bash -c 'for p in 2223 2224; do ssh-keyscan -p $p 127.0.0.1 2>/dev/null; done >> "$HOME/.ssh/known_hosts"'
  local lapx=(docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" flock-fleet-client env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME)
  local t0 v="0.1.0-dev.$(date +%Y%m%d%H%M%S)"
  say "1. install flock as a .NET tool, ~/.dotnet/tools first on PATH"
  dotnet pack "$repo/src/Flock" -c Release -p:Version="$v" -o "$state/client/nupkg" -v quiet -nologo >/dev/null
  "${lapx[@]}" dotnet tool update --global --add-source "$state/client/nupkg" --version "$v" --allow-downgrade Flock.Cli 2>&1 | tail -n 1 | tee -a "$log"
  t0=$SECONDS; say "2. flock fleet init"
  "${lapx[@]}" flock fleet init --advertise 127.0.0.1 --store-ssh ssh://dev@127.0.0.1:2223 --store-port 6392 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
  t0=$SECONDS; say "3. add-machine desktop (no ICU yet: must name the package and fail)"
  "${lapx[@]}" flock fleet add-machine desktop --ssh ssh://dev@127.0.0.1:2224 --slots 2 --transient --san 127.0.0.1 \
    --silo-port 11152 --gateway-port 30052 --redis 127.0.0.1:6392 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s; the printed root step, run as root on both machines"
  for n in server desktop; do docker exec "flock-fleet-bare-$n" bash -c 'apt-get update -qq && apt-get install -y -qq libicu-dev >/dev/null 2>&1'; done
  for m in desktop:2224:11152:30052:--transient server:2223:11151:30051:; do
    IFS=: read -r n p silo gw extra <<< "$m"
    t0=$SECONDS; say "add-machine $n"
    "${lapx[@]}" flock fleet add-machine "$n" --ssh "ssh://dev@127.0.0.1:$p" --slots 2 $extra --san 127.0.0.1 \
      --silo-port "$silo" --gateway-port "$gw" --redis 127.0.0.1:6392 2>&1 | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
  "${lapx[@]}" flock fleet status 2>&1 | tee -a "$log" || true
  local w
  for w in sample aspire-env aspire-testing; do
    [ -d "$state/client/work/$w/.git" ] || continue
    rm -f "$state/shared/planted-failure"
    t0=$SECONDS; say "a run: $w"
    docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$state/client/work/$w" flock-fleet-client \
      env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME flock test --plan plan.json --fleet 2>&1 | grep -E "joins|\] code:|environment|PASSED|FAILED" | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
}

scenario_auto() {
  begin auto
  # `flock test` with no flags and no plan file, in a fresh copy of the sample repository: the first run finds the test
  # project and runs it whole; the second splits it by the first run's class timings (shardSeconds 10 in the repo's
  # .flock.json, so this small project splits); with every agent stopped, the third falls back to the client alone.
  ensure redis client agent-1 agent-2
  local w="$state/client/work/auto" src
  src="$(cd "$here/../sample" && pwd)"
  rm -rf "$w"; mkdir -p "$w"; cp -r "$src/Sample.Tests" "$w/"
  printf '{ "repoName": "FlockAuto", "shardSeconds": 10 }\n' > "$w/.flock.json"
  git -C "$w" init -q -b main && git -C "$w" add -A && git -C "$w" -c user.email=s@x -c user.name=s commit -qm sample
  local i t0
  for i in 1 2; do
    t0=$SECONDS; say "run $i: flock test (agents online)"
    FLOCK_REPO=auto "$F" fl test 2>&1 | grep -E "^[0-9:]+ (mode|fleet|plan|  )|PASSED|FAILED" | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
  ensure_down agent-1 agent-2 agent-3
  t0=$SECONDS; say "run 3: flock test (every agent stopped)"
  FLOCK_REPO=auto "$F" fl test 2>&1 | grep -E "^[0-9:]+ (mode|fleet|plan|  )|PASSED|FAILED" | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
}

scenario_firstrun() {
  begin firstrun
  # The owner's first run as docs/fleet.md ("Set up") now has it, from nothing: the same bare machines as `bare`,
  # with round 8's flow: add-machine server --store sets the fleet up (no fleet init), add-machine --repo, the root
  # steps as one ssh line, a push fleet (no port on the laptop), and `flock test` with no flags and no plan file.
  ensure client
  local repo r="$state/bare" lap="$state/client/bare-laptop"
  repo="$(cd "$here/../.." && pwd)"
  docker build -q -t flock-bare-node "$here/bare" >/dev/null
  docker rm -f flock-fleet-bare-server flock-fleet-bare-desktop flock-redis >/dev/null 2>&1 || true
  docker run --rm -v "$state:/s" alpine rm -rf /s/bare /s/client/bare-laptop >/dev/null 2>&1 || true
  mkdir -p "$r/server-home" "$r/desktop-home" "$r/keys" "$lap"
  cp "$state/client/home/.ssh/id_ed25519.pub" "$r/keys/"
  bare_start_script "$r"
  local m n p
  for m in server:2223 desktop:2224; do
    n="${m%%:*}"; p="${m##*:}"
    docker run -d --name "flock-fleet-bare-$n" --label flock.fleet=sandbox --network host --pid host --init -v "$r/keys:/keys:ro" -v "$r:/r:ro" \
      -v "$state/shared:/shared" -v /var/run/docker.sock:/var/run/docker.sock -v "$r/$n-home:$r/$n-home" \
      -e "TARGET_HOME=$r/$n-home" -e "SSHD_PORT=$p" --entrypoint bash flock-bare-node /r/start.sh >/dev/null
  done
  sleep 2
  docker exec flock-fleet-client bash -c 'for p in 2223 2224; do ssh-keyscan -p $p 127.0.0.1 2>/dev/null; done >> "$HOME/.ssh/known_hosts"'
  local lapx=(docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" flock-fleet-client env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME)
  local t0 start=$SECONDS v="0.1.0-dev.$(date +%Y%m%d%H%M%S)" w="$state/client/work/sample"
  say "1. install (install.sh's pack and tool update; install.sh itself is rehearsed with a fresh HOME)"
  dotnet pack "$repo/src/Flock" -c Release -p:Version="$v" -o "$state/client/nupkg" -v quiet -nologo >/dev/null
  "${lapx[@]}" dotnet tool update --global --add-source "$state/client/nupkg" --version "$v" --allow-downgrade Flock.Cli 2>&1 | tail -n 1 | tee -a "$log"
  t0=$SECONDS; say "2. add-machine server --store (no fleet yet: it is set up first, with Redis on server; no ICU there yet: stops at .NET and prints the root line)"
  "${lapx[@]}" flock fleet add-machine server --ssh ssh://dev@127.0.0.1:2223 --store --store-port 6392 --slots 2 --repo "$w" \
    --silo-port 11151 --gateway-port 30051 --redis 127.0.0.1:6392 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s; the root line, run as root on both machines (the sandbox has no sudo)"
  for n in server desktop; do docker exec "flock-fleet-bare-$n" bash -c 'apt-get update -qq && apt-get install -y -qq libicu-dev >/dev/null 2>&1'; done
  for m in server:2223:11151:30051: desktop:2224:11152:30052:--transient; do
    IFS=: read -r n p silo gw extra <<< "$m"
    t0=$SECONDS; say "3. add-machine $n --repo"
    "${lapx[@]}" flock fleet add-machine "$n" --ssh "ssh://dev@127.0.0.1:$p" --slots 2 $extra --repo "$w" \
      --silo-port "$silo" --gateway-port "$gw" --redis 127.0.0.1:6392 2>&1 | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
  for x in sample aspire-env; do
    [ -d "$state/client/work/$x/.git" ] || continue
    rm -f "$state/shared/planted-failure"
    t0=$SECONDS; say "4. flock test in $x (no flags, no plan)"
    docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$state/client/work/$x" flock-fleet-client \
      env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME flock test 2>&1 | grep -E "mode|plan:|joins|environment|PASSED|FAILED|next:" | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
  say "first run from nothing to the last result: $((SECONDS - start)) s"
}

scenario_update() {
  begin update
  # After `bare`: a new flock build on the laptop. `flock test` (no flags) finds both agents on the old build, updates
  # them (add-machine again, from machines.json) and runs; the next run has nothing to update; `flock fleet update`
  # then finds both up to date.
  local lap="$state/client/bare-laptop" repo t0
  repo="$(cd "$here/../.." && pwd)"
  [ -f "$lap/.config/flock/machines.json" ] || { say "no machines.json in the bare laptop: run scenarios.sh bare first"; return 1; }
  local lapx=(docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" flock-fleet-client env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME)
  local v="0.1.0-dev.$(date +%Y%m%d%H%M%S)"
  say "1. a new flock build on the laptop ($v)"
  dotnet pack "$repo/src/Flock" -c Release -p:Version="$v" -o "$state/client/nupkg" -v quiet -nologo >/dev/null
  "${lapx[@]}" dotnet tool update --global --add-source "$state/client/nupkg" --version "$v" --allow-downgrade Flock.Cli 2>&1 | tail -n 1 | tee -a "$log"
  local i
  for i in 2 3; do
    rm -f "$state/shared/planted-failure"
    t0=$SECONDS; say "$i. flock test in the sample (no flags)"
    docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$state/client/work/sample" flock-fleet-client \
      env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME flock test 2>&1 | grep -E "mode|updat|plan:|PASSED|FAILED" | tee -a "$log" || true
    say "took $((SECONDS - t0)) s"
  done
  t0=$SECONDS; say "4. flock fleet update"
  "${lapx[@]}" flock fleet update 2>&1 | tail -n 3 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
}

scenario_concurrent() {
  begin concurrent
  # Two `flock test` runs at once from one client (two repositories), sharing the agents and their content stores.
  ensure redis client agent-1 agent-2
  [ -d "$state/client/work/auto/.git" ] || { say "run scenarios.sh auto first (it makes the second repository)"; return 1; }
  rm -f "$state/shared/planted-failure"
  local t0=$SECONDS
  say "two runs at once: sample and auto"
  FLOCK_REPO=sample "$F" fl test > "$log.a" 2>&1 &
  local a=$!
  sleep 2
  FLOCK_REPO=auto "$F" fl test > "$log.b" 2>&1 || true
  wait "$a" || true
  grep -hE "\] code:|PASSED|FAILED" "$log.a" "$log.b" | tee -a "$log"
  say "both done in $((SECONDS - t0)) s"
}

scenario_push() {
  begin push
  # After `firstrun`: plain flock test from the bare laptop. While it runs, the client process must listen on no TCP
  # port at all; code and results travel over its own Orleans connections, and no SSH is needed for the run.
  local lap="$state/client/bare-laptop" t0 x pid
  [ -f "$lap/.config/flock/fleet.json" ] || { say "no fleet.json in the bare laptop: run scenarios.sh firstrun first"; return 1; }
  for x in sample aspire-env; do
    rm -f "$state/shared/planted-failure"
    t0=$SECONDS; say "flock test in $x (SSH_AUTH_SOCK unset, so no SSH could be used)"
    docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$state/client/work/$x" flock-fleet-client \
      env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME -u SSH_AUTH_SOCK flock test > "$log.$x" 2>&1 &
    local run=$!
    sleep 6
    pid="$(pgrep -n -f "Flock.dll test\$|flock test\$" || true)"
    say "listening TCP sockets of the client process (pid ${pid:-?}): $(ss -ltnpH 2>/dev/null | grep -c "pid=${pid:-x}," || true)"
    wait "$run" || true
    grep -E "snapshot:|\] code:|code transfer|could not get|PASSED|FAILED" "$log.$x" | tee -a "$log"
    say "took $((SECONDS - t0)) s"
  done
}

scenario_doctor() {
  begin doctor
  # After `firstrun`: flock fleet doctor in the sample with everything up; then with desktop's agent stopped and a tool
  # the sample requires that no machine has; then after the fix it printed for the agent (flock fleet update desktop).
  local lap="$state/client/bare-laptop" w="$state/client/work/sample" t0
  [ -f "$lap/.config/flock/machines.json" ] || { say "run scenarios.sh firstrun first"; return 1; }
  local lapx=(docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$w" flock-fleet-client env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME)
  t0=$SECONDS; say "1. doctor, all up"
  "${lapx[@]}" flock fleet doctor 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
  cp "$w/.flock.json" "$w/.flock.json.bak"
  printf '{ "repoName": "FlockSample", "requires": ["no-such-tool-xyz"] }\n' > "$w/.flock.json"
  docker exec -u dev flock-fleet-bare-desktop pkill -f "desktop-home/.local/share/flock/app/Flock.dll agent" || true
  sleep 3
  t0=$SECONDS; say "2. doctor, desktop's agent stopped, a required tool missing everywhere"
  "${lapx[@]}" flock fleet doctor 2>&1 | tee -a "$log" || true
  say "took $((SECONDS - t0)) s"
  mv "$w/.flock.json.bak" "$w/.flock.json"
  say "3. the printed fix for the agent, then doctor again"
  "${lapx[@]}" flock fleet update desktop 2>&1 | tail -n 1 | tee -a "$log" || true
  "${lapx[@]}" flock fleet doctor 2>&1 | tail -n 1 | tee -a "$log" || true
}

scenario_tools() {
  begin tools
  # After `bare` or `firstrun`: a repository whose every shard requires Playwright's Chromium (headless shell), which the
  # bare machines lack, and its system libraries too. First run: no machine can take a shard, and the run says why. Then
  # the root line `flock fleet doctor` prints is run on each machine, and the second run passes: each agent builds, installs
  # the browser without root with the Playwright CLI from its own build output, and gets shards.
  local lap="$state/client/bare-laptop" w="$state/client/work/tools" out="$state/tools.out" src t0 fix n
  [ -f "$lap/.config/flock/machines.json" ] || { say "run scenarios.sh firstrun first"; return 1; }
  src="$(cd "$here/../sample" && pwd)"
  rm -rf "$w"; mkdir -p "$w"; cp -r "$src/Sample.Tests" "$w/"
  sed -i 's|<PackageReference Include="xunit.v3"|<PackageReference Include="Microsoft.Playwright" Version="1.56.0" />\n    <PackageReference Include="xunit.v3"|' "$w/Sample.Tests/Sample.Tests.csproj"
  printf '{ "repoName": "FlockTools", "requires": ["~/.cache/ms-playwright/chromium_headless_shell-*"] }\n' > "$w/.flock.json"
  git -C "$w" init -q -b main && git -C "$w" add -A && git -C "$w" -c user.email=s@x -c user.name=s commit -qm tools
  local lapx=(docker exec -i -e "HOME=$lap" -e "PATH=$lap/.dotnet/tools:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" -w "$w" flock-fleet-client env -u FLOCK_FLEET_FILE -u XDG_STATE_HOME)
  local show="joins|installed|cannot start|can take|PASSED|FAILED"
  local clear='rm -rf "$HOME/.cache/ms-playwright"'
  for n in server desktop; do docker exec -u dev "flock-fleet-bare-$n" bash -c "$clear"; done

  if docker exec flock-fleet-bare-server bash -c '! ldconfig -p | grep -q libnspr4.so'; then
    t0=$SECONDS; say "flock test in a repository that requires Playwright's Chromium; no machine has it or its libraries"
    "${lapx[@]}" flock test > "$out" 2>&1 && { say "FAIL: the run passed although no machine can start the browser"; return 1; }
    grep -E "$show" "$out" | tee -a "$log"
    grep -q "no machine in the run can take" "$out" || { say "FAIL: the run does not say that no machine can take the shards"; return 1; }
    say "took $((SECONDS - t0)) s; now the fix doctor prints, on each machine"
    fix="$("${lapx[@]}" flock fleet doctor 2>&1 | sed -n "s/.*fix (root, there): //p" | grep libnspr4 | head -n 1 || true)"
    [ -n "$fix" ] || { say "FAIL: doctor prints no fix for the libraries"; return 1; }
    say "$fix"
    for n in server desktop; do docker exec -e DEBIAN_FRONTEND=noninteractive "flock-fleet-bare-$n" bash -c "${fix//sudo /}" >> "$log" 2>&1; done
  fi

  rm -f "$state/shared/planted-failure"
  for n in server desktop; do docker exec -u dev "flock-fleet-bare-$n" bash -c "$clear"; done
  t0=$SECONDS; say "flock test: the machines have the libraries, and no browser"
  "${lapx[@]}" flock test > "$out" 2>&1 || true
  grep -E "$show" "$out" | tee -a "$log"
  say "took $((SECONDS - t0)) s"
  for n in server desktop; do say "$n: $(docker exec -u dev "flock-fleet-bare-$n" bash -c 'ls "$HOME/.cache/ms-playwright" 2>&1 | tr "\n" " "')"; done
  grep -q "installed without root" "$out" || { say "FAIL: no agent installed the browser"; return 1; }
  grep -q "^PASSED" "$out" || { say "FAIL: the run did not pass"; return 1; }
}

scenario_samename() {
  begin samename
  # Two test projects named Tests.csproj in different folders: a/ with the sample's six classes (about 65 s of tests),
  # b/ with one short class. Run twice on the client alone (--local): the second plan splits a/ by its own timings
  # (shardSeconds 15) and leaves b/ whole, and timings.json keeps one entry per path.
  ensure client
  local w="$state/client/work/samename" src i
  src="$(cd "$here/../sample" && pwd)"
  rm -rf "$w"; mkdir -p "$w/a" "$w/b"
  cp -r "$src/Sample.Tests/." "$w/a/"; mv "$w/a/Sample.Tests.csproj" "$w/a/Tests.csproj"
  cp "$w/a/Tests.csproj" "$w/b/"; cp "$w/a/EmailsTests.cs" "$w/b/"
  sed -i 's/namespace Sample.Tests/namespace Other.Tests/' "$w/b/EmailsTests.cs"
  printf '{ "repoName": "FlockSameName", "shardSeconds": 15 }\n' > "$w/.flock.json"
  git -C "$w" init -q -b main && git -C "$w" add -A && git -C "$w" -c user.email=s@x -c user.name=s commit -qm samename
  for i in 1 2; do
    rm -f "$state/shared/planted-failure"
    say "run $i: flock test --local"
    FLOCK_REPO=samename "$F" fl test --local 2>&1 | grep -E "plan:|  |PASSED|FAILED" | tee -a "$log" || true
  done
  say "timings.json keys: $(python3 -c "import json,sys;print(' '.join(json.load(open(sys.argv[1]))['projects']))" "$w/.flock/timings.json")"
}

scenario_security() {
  begin security
  ensure redis client agent-1 agent-2
  # Every port of the fleet, while a run is in flight (the client itself listens on none).
  start_run plan.json
  wait_for "snapshot:" 60
  local port name probe
  for port in 6390 11111 30001; do
    case "$port" in 6390) name=redis ;; 11111) name="agent-1 silo" ;; 30001) name="agent-1 gateway" ;; esac
    for who in none rogue client; do
      local args=(-connect "127.0.0.1:$port" -servername flock-fleet -CAfile "$state/ca/ca.crt")
      [ "$who" = rogue ] && args+=(-cert "$state/rogue/tls/node.crt" -key "$state/rogue/tls/node.key")
      [ "$who" = client ] && args+=(-cert "$state/client/tls/node.crt" -key "$state/client/tls/node.key")
      # Send a byte after the handshake: TLS 1.3 servers reject a missing or foreign client certificate only then.
      probe="$(printf 'x' | timeout 5 openssl s_client "${args[@]}" -ign_eof 2>&1 || true)"
      local verdict="accepted"
      echo "$probe" | grep -qiE "alert|handshake failure|certificate required|unknown ca|bad certificate|errno|Connection refused|unexpected eof" && verdict="rejected"
      printf '%-20s %-7s %s (%s)\n' "$name" "$who" "$verdict" "$(echo "$probe" | grep -oiE "alert [a-z ]+|certificate required|unknown ca|Verify return code: [0-9]+ \([a-z ]+\)" | head -1)" | tee -a "$log"
    done
  done
  finish_run
}

all=(normal ssh-compare join peers network peercache images wake kill kill-coordinator placement warm-env transfer redis-restart pause churn drain mismatch security add-machine transient diagnostics bootstrap bare firstrun update auto concurrent push doctor tools samename)
[ $# -gt 0 ] || { sed -n '2,7p' "$0"; exit 2; }
[ "$1" = all ] && set -- "${all[@]}"
for s in "$@"; do
  "scenario_${s//-/_}"
done
