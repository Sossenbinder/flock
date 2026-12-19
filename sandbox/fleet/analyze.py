#!/usr/bin/env python3
"""Summarise one fleet run from its events.jsonl: who joined when, who ran what, what was lost, bytes, environments.

    analyze.py <events.jsonl> [--since <iso time of an action>] [--label text]
"""
import json
import sys
from collections import Counter, defaultdict
from datetime import datetime


def ts(e):
    return datetime.fromisoformat(e["ts"])


def main():
    path = sys.argv[1]
    marks = {}
    args = sys.argv[2:]
    while args:
        if args[0] == "--mark" and len(args) >= 2:
            name, _, when = args[1].partition("=")
            marks[name] = datetime.fromisoformat(when)
            args = args[2:]
        else:
            args = args[1:]
    events = [json.loads(line) for line in open(path) if line.strip()]
    start = next(e for e in events if e["type"] == "runStarted")
    t0 = ts(start)
    end = next((e for e in events if e["type"] == "runFinished"), None)

    def rel(e_or_dt):
        d = e_or_dt if isinstance(e_or_dt, datetime) else ts(e_or_dt)
        return f"{(d - t0).total_seconds():6.1f}s"

    print(f"run {start['runId']}: {len(start['shards'])} shards")
    for name, when in marks.items():
        print(f"  mark {name:<22} at {rel(when)}")
    for e in events:
        t = e["type"]
        if t in ("hostJoined", "hostDropped", "hostSkipped", "coordinatorActivated", "runCancelled"):
            print(f"  {rel(e)} {t:<20} {e.get('host', '-'):<9} {e.get('reason', '')}")
        elif t == "codeTransferred":
            print(f"  {rel(e)} {t:<20} {e['host']:<9} {e['bytes']} bytes in {e.get('durationSeconds', 0)} s")
        elif t in ("envReused", "envReady", "envStarting", "envFailed", "envPurged"):
            extra = f"uptime {e.get('uptimeSeconds', 0):.0f} s" if t == "envReused" else f"{e.get('durationSeconds', '')} s"
            print(f"  {rel(e)} {t:<20} {e['host']:<9} {e.get('envKey', '')} {extra} {(e.get('error') or '')[:120]}")
        elif t in ("buildFinished", "buildFailed"):
            print(f"  {rel(e)} {t:<20} {e['host']:<9} {e.get('durationSeconds', '')} s")
        elif t in ("shardFinished", "shardTimedOut") and e.get("outcome") != "passed":
            print(f"  {rel(e)} {'shard ' + e['outcome']:<20} {e['host']:<9} {e['shard']} attempt {e['attempt']} after {e.get('durationSeconds')} s"
                  + (f"; {(e.get('error') or '').splitlines()[0][:100]}" if e.get("error") else ""))

    finals = {}
    per_host = Counter()
    attempts = Counter()
    first_shard = {}
    for e in events:
        if e["type"] == "shardStarted":
            first_shard.setdefault(e["host"], ts(e))
        if e["type"] in ("shardFinished", "shardTimedOut"):
            attempts[e["host"]] += 1
            finals[e["shard"]] = e
    for e in finals.values():
        per_host[e["host"]] += 1
    loads = defaultdict(list)
    for e in events:
        if e["type"] == "machineStatus" and e.get("cpuLoad") is not None:
            loads[e["host"]].append(e["cpuLoad"])
    print("  machine   shards attempts first-shard  mean-cpu")
    hosts = sorted(set(list(attempts) + [e.get("host") for e in events if e["type"] == "hostJoined"]))
    for h in hosts:
        if not h:
            continue
        mean = f"{100 * sum(loads[h]) / len(loads[h]):5.0f} %" if loads[h] else "    -"
        fs = rel(first_shard[h]) if h in first_shard else "      -"
        print(f"  {h:<9} {per_host[h]:>6} {attempts[h]:>8} {fs:>11}  {mean}")
    outcome = Counter(e["outcome"] for e in finals.values())
    if end:
        print(f"  result: {end.get('outcome')} in {end.get('durationSeconds')} s; tests passed {end.get('passed')}, failed {end.get('failed')}; "
              f"final shard outcomes {dict(outcome)}")


if __name__ == "__main__":
    main()
