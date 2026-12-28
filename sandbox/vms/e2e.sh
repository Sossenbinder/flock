#!/usr/bin/env bash
# docs/fleet.md on three virtual machines, from nothing, as CI runs it: add-machine over SSH with its root steps, doctor, a run, an
# agent restart, a machine cut off in the middle of a run and back, a power cut, an update. About seven minutes. Every check
# that fails ends it with status 1. Needs what vms.sh needs; the machines stay up afterwards (vms.sh down).
#   e2e.sh [step]...      all steps in order, or only these (install server desktop run restart cutoff power update);
#                         random: not among them, five minutes of sandbox/compare/steps.py on the fleet, agents being killed
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
out="${FLOCK_VMS:-$here/../.out/vms}/results"
mkdir -p "$out"
vm() { "$here/vms.sh" "$@"; }
# As typed in a new terminal on the laptop, in the repository to test.
laptop() { vm ssh laptop "cd ~/frameworks && bash -ic $(printf %q "$1") 2>&1" < /dev/null | grep --line-buffered -v 'no job control in this shell\|cannot set terminal process group'; }
say() { printf '\n=== %s (%s s)\n' "$*" "$SECONDS"; }
fail() { echo "FAILED: $*"; exit 1; }
expect() { grep -qE -- "$2" "$1" || { cat "$1"; fail "$3: no line matches '$2'"; }; }
count() { grep -cE -- "$2" "$1" || true; }

# add-machine, the printed line for what needs root, add-machine again: what a user does.
add() {
  local name="$1" log="$out/add-$1.log" root; shift
  if ! laptop "flock fleet add-machine $name --ssh dev@$name --repo . --slots 1 $*" | tee "$log"; then
    root="$(grep -m1 '^ *ssh -t ' "$log" || true)"
    [ -n "$root" ] || fail "add-machine $name failed without saying what to do"
    say "$name: the line for root"
    laptop "$root" > "$out/root-$name.log" || { tail -20 "$out/root-$name.log"; fail "the printed root line"; }
    laptop "flock fleet add-machine $name --ssh dev@$name --repo . --slots 1 $*" | tee "$log" || fail "add-machine $name after its root steps"
  fi
  expect "$log" "\[$name\] joined the fleet" "add-machine $name"
}

online() { # name seconds: until flock fleet status shows it online
  local name="$1" end=$((SECONDS + $2))
  until laptop 'flock fleet status' > "$out/status.log" && grep -qE "^ *$name +online" "$out/status.log"; do
    [ $SECONDS -lt $end ] || { cat "$out/status.log"; fail "$name is not online after $2 s"; }
    sleep 1
  done
}

step_install() {
  say "flock on the laptop, from this source tree"
  git -C "$repo" ls-files -z --cached --others --exclude-standard | (cd "$repo" && tar c --null --ignore-failed-read -T - 2>/dev/null) | vm ssh laptop 'rm -rf ~/flock ~/frameworks; mkdir -p ~/flock && tar x -C ~/flock && cp -r ~/flock/samples/frameworks ~/frameworks && cd ~/frameworks && git init -q'
  vm ssh laptop 'cd ~/flock && ./install.sh' < /dev/null
}

step_server() {
  say "the always-on machine: store and first agent"
  add server --store
}

step_desktop() {
  say "a second machine that comes and goes"
  add desktop --transient
  laptop 'flock fleet doctor' | tee "$out/doctor.log" || fail "doctor found a problem"
  expect "$out/doctor.log" 'all good' doctor
}

step_run() {
  say "a run: 4 projects, 4 test frameworks, one flaky test in each"
  laptop 'flock test' | tee "$out/run.log" || fail "the run"
  expect "$out/run.log" 'mode: fleet \(desktop, server online\)' "the mode"
  expect "$out/run.log" '^PASSED: 24 passed \(4 flaky\), 0 failed' "the result"
  expect "$out/run.log" ' desktop +[0-9]+s ' "work for desktop"
  expect "$out/run.log" ' server +[0-9]+s ' "work for server"
  vm ssh laptop 'ls ~/frameworks/.flock/runs/*/{server,desktop}/*.trx' < /dev/null > /dev/null || fail "no TRX files from both machines"
}

step_restart() {
  say "the agent restarts, by hand and with its machine"
  vm ssh desktop 'systemctl --user restart flock-agent' < /dev/null
  online desktop 60
  vm ssh desktop 'sudo systemctl reboot' < /dev/null || true
  sleep 5
  online desktop 120 # nobody logs in there: linger starts it
}

step_cutoff() {
  say "desktop's cable is pulled during a run, and plugged in again"
  # Longer tests, as an uncommitted change: 8 s a test.
  vm ssh laptop "sed -i 's/Seconds = [0-9]*/Seconds = 8/' ~/frameworks/Work.cs" < /dev/null
  laptop 'flock test' > "$out/cutoff.log" &
  local run=$! end=$((SECONDS + 150))
  until grep -qE '\[desktop\] .* started' "$out/cutoff.log"; do [ $SECONDS -lt $end ] || { cat "$out/cutoff.log"; fail "desktop never started a shard"; }; sleep 0.5; done
  sleep 3
  vm cable desktop off; echo "cable out at $SECONDS s"
  until grep -qE '\[desktop\] (dropped|.*lost)' "$out/cutoff.log"; do [ $SECONDS -lt $end ] || { cat "$out/cutoff.log"; fail "nobody noticed"; }; sleep 0.5; done
  echo "noticed at $SECONDS s"
  vm cable desktop on
  wait $run || { cat "$out/cutoff.log"; fail "the run did not survive it"; }
  tail -25 "$out/cutoff.log"
  expect "$out/cutoff.log" '^PASSED: 24 passed \([34] flaky\), 0 failed' "the result"
  [ "$(count "$out/cutoff.log" '\[desktop\] joins')" -ge 2 ] || fail "desktop did not come back into the same run"
  online desktop 90
}

step_power() {
  say "desktop loses its power during a run"
  laptop 'flock test' > "$out/power.log" &
  local run=$! end=$((SECONDS + 150))
  until grep -qE '\[desktop\] .* started' "$out/power.log"; do [ $SECONDS -lt $end ] || { cat "$out/power.log"; fail "desktop never started a shard"; }; sleep 0.5; done
  vm kill desktop
  wait $run || { cat "$out/power.log"; fail "the run did not survive it"; }
  expect "$out/power.log" '^PASSED: 24 passed' "the result"
  vm start desktop
  online desktop 120
}

step_update() {
  say "a new flock on the laptop: flock test updates the agents first"
  vm ssh laptop "sed -i 's/Seconds = [0-9]*/Seconds = 1/' ~/frameworks/Work.cs; echo '// a change' >> ~/flock/src/Flock/Program.cs; cd ~/flock && ./install.sh | tail -1" < /dev/null
  laptop 'flock test' | tee "$out/update.log" | grep -iE 'updat|joins|PASSED' || fail "the run after the update"
  expect "$out/update.log" '^PASSED: 24 passed' "the result"
  local version; version="$(laptop 'flock --version')"
  [ "$(count "$out/update.log" "joins .*flock ${version%%+*}")" = 2 ] || fail "not both agents run ${version%%+*}"
}

step_random() {
  say "random changes, each result against a fresh copy"
  laptop "cd ~ && python3 flock/sandbox/compare/steps.py steps/shop --minutes 5 --frameworks net10.0 --fleet --often 0.2 --disturb 'ssh dev@desktop systemctl --user kill -s KILL flock-agent' --disturb 'ssh dev@server systemctl --user restart flock-agent'" | tee "$out/random.log" || fail "random steps"
  expect "$out/random.log" '^SAME: ' "the result"
}

steps=("$@"); [ $# -gt 0 ] || steps=(install server desktop run restart cutoff power update)
for s in "${steps[@]}"; do "step_$s"; done
say "all passed: ${steps[*]}"
