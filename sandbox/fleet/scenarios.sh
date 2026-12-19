#!/usr/bin/env bash
# Repeatable fleet scenarios on the sandbox (sandbox/fleet/README.md). Each writes .state/results/<scenario>.log (the
# client's output, plus the node actions with their times) and prints a summary computed from the run's events.jsonl.
#
#   scenarios.sh <scenario>...   normal join kill kill-coordinator placement warm-env transfer redis-restart pause churn mismatch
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
    git -C "$work" add -A && git -C "$work" -c user.name=sandbox -c user.email=sandbox@localhost commit -qm "payload"
  fi
  du -sh "$work/.git" | tee -a "$log"
  say "resetting every agent's mirror, so the first run starts from nothing"
  for n in agent-1 agent-2 agent-3; do rm -rf "$state/$n/flock-home/FlockSample"; done
  say "run 1: fresh mirrors"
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
  grep -h "code transfer:" "$log" | tee -a "$log.summary"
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
  mark "start agent-p2 (fleet protocol 2)"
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

all=(normal join kill kill-coordinator placement warm-env transfer redis-restart pause churn mismatch)
[ $# -gt 0 ] || { sed -n '2,7p' "$0"; exit 2; }
[ "$1" = all ] && set -- "${all[@]}"
for s in "$@"; do
  "scenario_${s//-/_}"
done
