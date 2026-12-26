#!/usr/bin/env bash
# The pictures in README.md and docs/ui.md, taken from real runs on the three virtual machines: a made-up shop
# (sandbox/ui/shop.sh), tested by server and desktop. Needs them set up (vms.sh up; e2e.sh install server desktop), Python 3, and
# Node with playwright (npm i playwright in <dir>, given as NODE_PATH=<dir>/node_modules).
#   demo.sh [out-dir]       default: docs/ui
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="$(mkdir -p "${1:-$here/../../docs/ui}" && cd "${1:-$here/../../docs/ui}" && pwd)"
state="${FLOCK_VMS:-$here/../.out/vms}"
port=5180
vm() { "$here/vms.sh" ssh laptop "$@"; }
path='PATH=~/.dotnet/tools:$PATH' # before util-linux's flock
shop() { vm "bash -lc $(printf %q "$path; cd ~/shop && $1")" < /dev/null; }
work="$(mktemp -d)"
trap 'kill $(jobs -p) 2>/dev/null; vm "pkill -f \"flock ui\"" < /dev/null || true; rm -rf "$work"' EXIT

echo "two shards at once on each machine"
for name in server desktop; do vm "bash -lc '$path; flock fleet add-machine $name --ssh dev@$name --slots 2 | tail -1'" < /dev/null; done

echo "the shop, and two runs that teach flock how long its tests take"
vm 'rm -rf ~/shop ~/.local/state/flock/runs; cat > shop.sh; bash shop.sh ~/shop > /dev/null' < "$here/../ui/shop.sh"
shop 'flock test > /dev/null; flock test | tail -1'

echo "the web view, through a tunnel"
shop "{ nohup flock ui --port $port & } > ~/ui.log 2>&1"
ssh -N -i "$state/id" -p 2210 -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -L "$port:127.0.0.1:$port" dev@127.0.0.1 &
for i in {1..60}; do curl -fs "http://127.0.0.1:$port/" > /dev/null && break; [ $i != 60 ] || { vm 'cat ~/ui.log' < /dev/null; exit 1; }; sleep 0.5; done
url="$(vm 'grep -om1 "http://localhost:[^ ]*" ~/ui.log' < /dev/null)"

echo "a recorded run, photographed in the middle"
python3 "$here/cast.py" "$work/run.svg" "flock test" "$here/vms.sh" ssh laptop -tt "bash -lc '$path; stty cols 112; cd ~/shop && TERM=xterm-256color flock test'" > "$work/run.log" &
run=$!
until grep -q passed "$work/run.log" 2> /dev/null; do kill -0 $run; sleep 0.2; done
sleep 4 # half way
node "$here/shots.mjs" "$url" "$out" live
wait $run
mv "$work/run.svg" "$out/run.svg"

echo "a run with a new machine's downloads, and one that fails"
"$here/vms.sh" ssh desktop 'systemctl --user stop flock-agent; rm -rf ~/.nuget/packages ~/.flock/store; systemctl --user start flock-agent' < /dev/null
shop 'flock test | tail -1'
node "$here/shots.mjs" "$url" "$out" network fleet
vm 'FAIL=1 bash shop.sh ~/shop > /dev/null' < /dev/null
shop 'flock test | tail -2' || true
node "$here/shots.mjs" "$url" "$out" failed history
ls -l "$out"
