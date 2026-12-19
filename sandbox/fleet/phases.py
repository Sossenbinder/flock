#!/usr/bin/env python3
"""Where a run's wall time went, from its events.jsonl (SSH or fleet mode, same events).

    phases.py <events.jsonl>...

Per run: until the host joined, preparation (fetch, builds, environment) until the first shard, slot time busy
with shards, gaps between one shard ending and the next starting on the same slot, and the tail after the last shard.
"""
import json
import sys
from collections import defaultdict
from datetime import datetime


def ts(e):
    return datetime.fromisoformat(e["ts"]).timestamp()


def analyse(path):
    ev = [json.loads(line) for line in open(path) if line.strip()]
    start = next(e for e in ev if e["type"] == "runStarted")
    end = next((e for e in ev if e["type"] == "runFinished"), ev[-1])
    t0, t1 = ts(start), ts(end)
    mode = start.get("mode") or "ssh"
    joined = [ts(e) for e in ev if e["type"] == "hostJoined"]
    started = {}
    busy = 0.0
    slot_runs = defaultdict(list)  # (host, slot) -> [(start, end)]
    for e in ev:
        key = (e.get("shard"), e.get("attempt"))
        if e["type"] == "shardStarted":
            started[key] = (ts(e), e.get("host"), e.get("slot", 0))
        elif e["type"] in ("shardFinished", "shardTimedOut") and key in started:
            s, host, slot = started.pop(key)
            # Fleet mode records finish events when the client hears of them; the attempt's own duration is exact.
            d = e.get("durationSeconds") or (ts(e) - s)
            busy += d
            slot_runs[(host, slot)].append((s, s + d))
    first_shard = min((r[0] for runs in slot_runs.values() for r in runs), default=t1)
    last_end = max((r[1] for runs in slot_runs.values() for r in runs), default=t1)
    gaps = []
    for runs in slot_runs.values():
        runs.sort()
        gaps += [b[0] - a[1] for a, b in zip(runs, runs[1:]) if b[0] - a[1] > 0]
    builds = sum(e.get("durationSeconds") or 0 for e in ev if e["type"] == "buildFinished")
    env = next((e for e in ev if e["type"] in ("envReady", "envReused")), None)
    fetch = [e for e in ev if e["type"] == "codeTransferred"]
    slots = len(slot_runs)
    wall = t1 - t0
    print(f"{start['runId']} ({mode}): {wall:.0f} s wall, {end.get('outcome')}, passed {end.get('passed')}, failed {end.get('failed')}")
    print(f"  until a host joined      {(min(joined) - t0) if joined else 0:6.1f} s")
    print(f"  preparation to 1st shard {first_shard - t0:6.1f} s   (builds {builds:.0f} s in sequence"
          + (f", environment {env['type']} {env.get('durationSeconds', 0):.0f} s" if env else "")
          + (f", fetch {sum(f['bytes'] for f in fetch)} B in {sum(f.get('durationSeconds') or 0 for f in fetch):.1f} s" if fetch else "") + ")")
    print(f"  shards                   {last_end - first_shard:6.1f} s   ({busy:.0f} slot-seconds busy on {slots} slots"
          + f" = {100 * busy / max(1, slots * (last_end - first_shard)):.0f} % utilised)")
    print(f"  gaps between shards      {sum(gaps):6.1f} s   total over {len(gaps)} hand-overs (mean {sum(gaps) / max(1, len(gaps)):.2f} s)")
    print(f"  tail after last shard    {t1 - last_end:6.1f} s")


for p in sys.argv[1:]:
    analyse(p)
