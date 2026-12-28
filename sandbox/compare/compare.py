#!/usr/bin/env python3
"""Does flock report what `dotnet test` reports? Runs both on one checkout and compares every test: name, outcome, number of cases,
and the exit code. It reads the TRX files itself and merges them with code of its own, so that a mistake of flock's in doing so shows.

    compare.py <checkout> [--solution X.sln] [--runs local,split,fleet] [--baseline 2] [--out DIR]

`dotnet test -c Release` runs --baseline times: names that change from one run to the next (random data, addresses) are compared by
number only, and tests whose outcome changes are listed as flaky. Then flock:
    local    flock test --local, every project whole
    split    the same with each project in three shards, by the timings of the run before
    fleet    the same shards on the fleet
Exit 0: no difference. 1: differences, listed in the output and in DIR/report.json. 2: could not compare.
The checkout runs foreign code: use a virtual machine or a container without credentials (README.md here)."""
import argparse, collections, contextlib, json, os, re, shutil, subprocess, sys, time
import xml.etree.ElementTree as ET

NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
FAILURES = {"Failed", "Error", "Timeout", "Aborted"}
Test = collections.namedtuple("Test", "assembly framework cls name")


def read_trx(path, roots):
    """The results of one TRX file: [(Test, outcome)]. Checkout and worktree paths in names become <root>."""
    tree = ET.parse(path).getroot()
    where = {}
    for unit in tree.iter(NS + "UnitTest"):
        method = unit.find(NS + "TestMethod")
        storage = (unit.get("storage") or (method.get("codeBase") if method is not None else "") or "").replace("\\", "/").lower()
        framework = re.findall(r"(?:^|[/_])(net(?:coreapp)?\d+\.\d+)", storage)
        cls = (method.get("className") if method is not None else "") or ""
        where[unit.get("id")] = (os.path.splitext(os.path.basename(storage))[0], framework[-1] if framework else "", cls.split(",")[0].strip())
    out = []
    for r in tree.iter(NS + "UnitTestResult"):
        if r.find(NS + "InnerResults") is not None:
            continue
        assembly, framework, cls = where.get(r.get("testId"), ("", "", ""))
        name = r.get("testName") or "?"
        for root in roots:
            name = name.replace(root, "<root>")
        out.append((Test(assembly, framework, cls, name), r.get("outcome") or "NotExecuted"))
    return out


def run(cmd, cwd, log, timeout):
    started = time.time()
    with open(log, "w") as f:
        try:
            code = subprocess.run(cmd, cwd=cwd, stdout=f, stderr=subprocess.STDOUT, timeout=timeout, stdin=subprocess.DEVNULL).returncode
        except subprocess.TimeoutExpired:
            code = "timeout"
    print(f"  {' '.join(cmd)[:150]}: exit {code}, {time.time() - started:.0f} s", flush=True)
    return code


def tally(results):
    """{Test: Counter(outcome)}"""
    t = collections.defaultdict(collections.Counter)
    for test, outcome in results:
        t[test][outcome] += 1
    return t


class Compare:
    def __init__(self, a):
        self.a = a
        self.repo = os.path.abspath(a.checkout)
        self.out = os.path.abspath(a.out or os.path.join(self.repo, ".flock", "compare"))
        os.makedirs(self.out, exist_ok=True)
        # Where one would work: a global.json next to the solution counts only there, unless the root has something of its own.
        self.where = os.path.dirname(os.path.join(self.repo, a.solution or ""))
        if not os.path.exists(os.path.join(self.where, "global.json")) or any(f == "global.json" or f.endswith((".sln", ".slnx", "proj")) for f in os.listdir(self.repo)):
            self.where = self.repo
        with_platform = os.path.join(self.where, "global.json")
        text = open(with_platform, encoding="utf-8-sig").read() if os.path.exists(with_platform) else ""
        self.mtp = re.search(r'"runner"\s*:\s*"Microsoft\.Testing\.Platform"', text) is not None

    # -------------------------------------------------------------- dotnet test

    def baseline(self, n):
        d = os.path.join(self.out, f"dotnet-{n}")
        shutil.rmtree(d, ignore_errors=True)
        os.makedirs(d)
        target = [os.path.join(self.repo, self.a.solution)] if self.a.solution else []
        if self.mtp:
            return self.baseline_platform(n, d)
        code = run(["dotnet", "test", *target, "-c", "Release", "--logger", "trx;LogFilePrefix=r", "--results-directory", d, *(["-f", self.a.framework] if self.a.framework else [])],
                   self.where, os.path.join(d, "log.txt"), self.a.timeout)
        results = []
        for base, _, files in os.walk(d):
            for f in files:
                if f.endswith(".trx"):
                    results += read_trx(os.path.join(base, f), [self.repo])
        return self.without_windows(code, results, d), results

    def without_windows(self, code, results, d):
        """dotnet test ends with 1 on Linux when a project also targets .NET Framework, whatever its tests do. flock leaves such a
        framework out and says so, so what counts is what the tests did."""
        log = open(os.path.join(d, "log.txt"), errors="replace").read()
        if code == 0 or not re.search(r"Could not find 'mono' host|\.NETFramework,Version|\(net4\d+\).*(aborted|failed)", log):
            return code
        self.windows = True
        return int(any(o in FAILURES for _, o in results))

    def baseline_platform(self, n, d):
        """Microsoft.Testing.Platform: which option writes a TRX depends on the framework, so the names come from one run per project,
        the exit code and the total from a run of the whole."""
        target = ["--solution", os.path.join(self.repo, self.a.solution)] if self.a.solution else []
        code = run(["dotnet", "test", *target, "-c", "Release", "--no-progress", "--no-ansi", *(["-f", self.a.framework] if self.a.framework else [])], self.where, os.path.join(d, "log.txt"), self.a.timeout)
        results = []
        log = open(os.path.join(d, "log.txt"), errors="replace").read()
        for i, (project, framework) in enumerate(self.projects()):
            assets = subprocess.run(["dotnet", "msbuild", os.path.join(self.repo, project), "-nologo", "-getProperty:ProjectAssetsFile"], cwd=self.where, capture_output=True, text=True).stdout.strip()
            packages = open(assets).read() if os.path.exists(assets) else ""
            r = os.path.join(d, str(i))
            options = [["--report-xunit-trx"]] if '"xunit.v3.' in packages else []
            options += [["--report-trx"]] if '"Microsoft.Testing.Extensions.TrxReport/' in packages else []
            for option in [*options, ["--output", "Detailed"]]:
                if run(["dotnet", "test", "--project", os.path.join(self.repo, project), "-c", "Release", "--no-build", "--no-progress", "--no-ansi", *(["-f", framework] if framework else []),
                        "--results-directory", r, *option], self.where, os.path.join(d, f"{i}.txt"), self.a.timeout) != 5:
                    break  # 5: an option its framework does not know
            files = [f for f in (os.listdir(r) if os.path.isdir(r) else []) if f.endswith(".trx")]
            for f in files:
                results += read_trx(os.path.join(r, f), [self.repo])
            if option[0] == "--output":
                results += self.console(os.path.join(d, f"{i}.txt"), project, framework)
        said = re.search(r"^\s*total: (\d+)", log, re.M)
        if said and int(said.group(1)) != len(results):
            print(f"  note: dotnet test says {said.group(1)} tests, one run per project {len(results)}")
        return self.without_windows(code, results, d), results

    def console(self, path, project, framework):
        stem = os.path.splitext(os.path.basename(project))[0].lower()
        names = re.findall(r"^(passed|failed|skipped) (.+?)(?: \((?:\d+[a-z]+ ?)+\))?$", open(path, errors="replace").read(), re.M)
        return [(Test(stem, framework or "", "", n), {"passed": "Passed", "failed": "Failed"}.get(o, "NotExecuted")) for o, n in names]

    def settings(self):
        """The checkout's .flock.json, narrowed to what dotnet test runs: flock takes every test project of a repository, also those
        its solution does not list."""
        config = os.path.join(self.repo, ".flock.json")
        settings = json.load(open(config, encoding="utf-8-sig")) if os.path.exists(config) and not hasattr(self, "narrowed") else {}
        if not hasattr(self, "narrowed"):
            if self.a.framework:
                settings["frameworks"] = [self.a.framework]
            solution = self.a.solution or next((f for f in sorted(os.listdir(self.repo)) if f.endswith((".sln", ".slnx"))), None)
            if solution and os.path.exists(os.path.join(self.repo, solution)):
                listed = subprocess.run(["dotnet", "sln", solution, "list"], cwd=self.repo, capture_output=True, text=True).stdout.replace("\\", "/").splitlines()
                folder = os.path.dirname(solution)
                listed = {os.path.normpath(os.path.join(folder, l.strip())) for l in listed if l.strip().endswith("proj")}
                self.extra = sorted({p for p, _ in self.plan() if os.path.normpath(p) not in listed}) if listed else []
                if self.extra:
                    settings["exclude"] = [*settings.get("exclude", []), *self.extra]
                    print(f"  not in {solution}, left out: {', '.join(self.extra)}")
            self.narrowed = settings
        return json.loads(json.dumps(self.narrowed))

    def plan(self):
        r = subprocess.run([self.a.flock, "plan"], cwd=self.repo, capture_output=True, text=True, timeout=600)
        if r.returncode:
            sys.exit(f"flock plan: {r.stderr}")
        return sorted({(s["project"], s.get("framework") or "") for s in json.loads(r.stdout)["shards"]})

    def projects(self):
        if not hasattr(self, "planned"):
            with self.config(self.settings()):
                self.planned = self.plan()
        return self.planned

    @contextlib.contextmanager
    def config(self, settings):
        path = os.path.join(self.repo, ".flock.json")
        own = open(path, "rb").read() if os.path.exists(path) else None
        try:
            if settings:
                with open(path, "w") as f:
                    json.dump(settings, f)
            yield
        finally:
            if own is not None:
                open(path, "wb").write(own)
            elif os.path.exists(path):
                os.remove(path)

    # -------------------------------------------------------------- flock

    def flock(self, mode):
        settings = self.settings()
        if mode != "local":
            for p in {p for p, _ in self.projects()}:
                settings.setdefault("projects", {}).setdefault(p, {}).setdefault("shards", self.a.shards)
        with self.config(settings):
            before = set(self.runs())
            code = run([self.a.flock, "test", "--fleet" if mode == "fleet" else "--local", "--json"], self.repo, os.path.join(self.out, f"flock-{mode}.txt"), self.a.timeout)
        new = sorted(set(self.runs()) - before)
        if not new or not os.path.exists(os.path.join(new[-1], "summary.json")):
            return code, [], None, ["flock left no summary: " + " | ".join(open(os.path.join(self.out, f"flock-{mode}.txt"), errors="replace").read().strip().split("\n")[-6:])]
        summary = json.load(open(os.path.join(new[-1], "summary.json")))
        return code, *self.read_run(new[-1], summary)

    def runs(self):
        d = os.path.join(self.repo, ".flock", "runs")
        return [os.path.join(d, r) for r in os.listdir(d)] if os.path.isdir(d) else []

    def read_run(self, d, summary):
        """The run's results from its TRX files. What flock printed (counts per shard) has to agree with them."""
        problems, results = [], []
        plan = json.load(open(os.path.join(d, "plan.json")))
        files = collections.defaultdict(list)
        for base, _, names in os.walk(d):
            for f in names:
                m = re.match(r"(.+?)(?:\.attempt(\d+))?\.trx$", f)
                if m:
                    files[m.group(1)].append((int(m.group(2) or 1), os.path.join(base, f)))
        shown = {s["id"]: s for s in summary["shards"]}
        for shard in plan["shards"]:
            merged = {}
            for _, path in sorted(files.get(shard["id"], [])):
                roots = [m.group(0) for m in [re.search(r"/[^\"<>]*?/\.flock/[^/\"]+/wt-\d+", open(path, errors="replace").read())] if m] + [self.repo]
                try: read = read_trx(path, roots)
                except ET.ParseError as e: problems.append(f"{os.path.basename(path)} cannot be read: {e}"); continue
                names = {t.name for t, _ in read if not t.assembly}
                # Without classes, two tests can have one name; flock numbers them then: "adds", "adds #2".
                read = [(t._replace(name=t.name.rsplit(" #", 1)[0]) if t.name in names and re.search(r" #\d+$", t.name) and t.name.rsplit(" #", 1)[0] in names else t, o) for t, o in read]
                for test, counts in tally(read).items():
                    if not test.assembly:  # read from console output: no classes, no assembly
                        test = test._replace(assembly=os.path.splitext(os.path.basename(shard["project"]))[0].lower(), framework=shard.get("framework") or "")
                    old = merged.get(test)
                    bad = lambda c: sum(n for o, n in c.items() if o in FAILURES)
                    if old is None or sum(counts.values()) > sum(old.values()) or (sum(counts.values()) == sum(old.values()) and bad(counts) <= bad(old)):
                        merged[test] = counts
            for test, counts in merged.items():
                results += [(test, o) for o, n in counts.items() for _ in range(n)]
            says = shown.get(shard["id"])
            mine = collections.Counter("passed" if o == "Passed" else "failed" if o in FAILURES else "skipped" for c in merged.values() for o, n in c.items() for _ in range(n))
            if says is None:
                problems.append(f"shard {shard['id']} is not in flock's summary (notRun: {summary.get('notRun')})")
            elif any(says[k] != mine[k] for k in ("passed", "failed", "skipped")):
                problems.append(f"shard {shard['id']}: flock says {[says[k] for k in ('passed', 'failed', 'skipped')]}, its TRX files {[mine[k] for k in ('passed', 'failed', 'skipped')]}")
            if says and says["outcome"] == "passed" and not files.get(shard["id"]):
                problems.append(f"shard {shard['id']} passed without a results file")
        return results, summary, problems

    # -------------------------------------------------------------- the comparison

    def main(self):
        report = {"repository": os.path.basename(self.repo), "platform": "Microsoft.Testing.Platform" if self.mtp else "VSTest", "runs": {}}
        print(f"{report['repository']} ({report['platform']})", flush=True)
        base = [self.baseline(i + 1) for i in range(self.a.baseline)]
        tallies = [tally(r) for _, r in base]
        if not any(tallies):
            print("  dotnet test left no results; see " + os.path.join(self.out, "dotnet-1", "log.txt"))
            return 2
        names = set().union(*tallies)
        unstable = {t for t in names if len({sum(x[t].values()) if t in x else 0 for x in tallies}) > 1}
        flaky = {t for t in names - unstable if len({tuple(sorted(x[t].items())) for x in tallies}) > 1}
        outcomes = collections.Counter(o for _, o in base[0][1])
        assemblies = {(t.assembly, t.framework) for t in names}
        report.update(dotnet={"exit": [c for c, _ in base], "tests": len(base[0][1]), "outcomes": outcomes, "assemblies": len(assemblies),
                              "projectsNotInTheSolution": getattr(self, "extra", []), "leavesOutWindows": getattr(self, "windows", False), "namesThatChange": len(unstable), "flaky": sorted(self.show(t) for t in flaky)})
        print(f"  dotnet test: exit {report['dotnet']['exit']}, {len(base[0][1])} tests {dict(outcomes)} in {len(assemblies)} assemblies; {len(unstable)} names change from run to run, {len(flaky)} flaky")
        different = False
        for mode in self.a.runs.split(","):
            code, results, summary, problems = self.flock(mode)
            mine = tally(results)
            found = list(problems)
            here = {(t.assembly, t.framework) for t in mine}
            found += [f"assembly only in dotnet test: {a} {f}" for a, f in sorted(assemblies - here)]
            found += [f"assembly only in flock: {a} {f}" for a, f in sorted(here - assemblies)]
            both = assemblies & here
            loose = {(t.assembly, t.framework, t.cls, self.method(t)) for t in unstable}
            again, unlisted = [], []
            for t in sorted((names | set(mine)), key=str):
                if (t.assembly, t.framework) not in both or (t.assembly, t.framework, t.cls, self.method(t)) in loose:
                    continue
                theirs = [x.get(t, collections.Counter()) for x in tallies]
                if t not in mine and all(set(x) <= {"NotExecuted"} for x in theirs):
                    unlisted.append(self.show(t))  # NUnit does not mention its [Explicit] tests once there is a filter
                elif mine.get(t, collections.Counter()) not in theirs:
                    line = f"{self.show(t)}: dotnet test {[dict(x) for x in theirs]}, flock {dict(mine.get(t, {}))}"
                    (again if t in flaky else found).append(line)
            groups = [collections.Counter() for _ in range(len(tallies) + 1)]
            for g, x in zip(groups, [*tallies, mine]):
                for t, c in x.items():
                    k = (t.assembly, t.framework, t.cls, self.method(t))
                    if k in loose and (t.assembly, t.framework) in both:
                        g[k] += sum(c.values())
            found += [f"{' '.join(k)} (names change): dotnet test {[g[k] for g in groups[:-1]]} cases, flock {groups[-1][k]}"
                      for k in sorted(loose) if groups[-1][k] not in [g[k] for g in groups[:-1]]]
            codes = {c for c, _ in base}
            if code == "timeout" or (code == 0) not in {c == 0 for c in codes}:  # flock ends with 1 where Microsoft.Testing.Platform has 2 or 8
                found.append(f"exit code: dotnet test {sorted(map(str, codes))}, flock {code}")
            shards = len(summary["shards"]) if summary else 0
            retried = [f["name"] for f in (summary or {}).get("flakyTests") or []] + [f"{s['id']}: {s['retriedAfter']}" for s in (summary or {}).get("shards") or [] if s.get("retriedAfter")]
            report["runs"][mode] = {"exit": code, "tests": len(results), "outcomes": collections.Counter(o for _, o in results), "shards": shards,
                                    "machines": sorted({s["host"] for s in summary["shards"]}) if summary else [], "passedOnRetry": retried,
                                    "differences": found, "skippedByDotnetTestAndNotListed": unlisted, "flakyWithDotnetTest": again}
            print(f"  flock {mode}: exit {code}, {len(results)} tests {dict(report['runs'][mode]['outcomes'])}, {shards} shards; {len(found)} differences, {f'{len(unlisted)} skipped ones not listed, ' if unlisted else ''}{len(retried)} passed on retry")
            for line in found[:self.a.show]:
                print("    " + line[:400])
            if len(found) > self.a.show:
                print(f"    … and {len(found) - self.a.show} more in report.json")
            different |= bool(found)
        json.dump(report, open(os.path.join(self.out, "report.json"), "w"), indent=1)
        print("  " + ("DIFFERENT" if different else "SAME"))
        return 1 if different else 0

    @staticmethod
    def method(t):
        return re.split(r"[(<\[ ]", t.name, maxsplit=1)[0]

    @staticmethod
    def show(t):
        return f"[{t.assembly} {t.framework}] {'' if t.name.startswith(t.cls) else t.cls + '.'}{t.name}"


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("checkout")
    p.add_argument("--solution", help="what dotnet test runs, when the checkout has more than one solution or none at its root")
    p.add_argument("--runs", default="local,split")
    p.add_argument("--baseline", type=int, default=2)
    p.add_argument("--shards", type=int, default=3)
    p.add_argument("--framework", help="only this target framework")
    p.add_argument("--flock", default=os.path.expanduser("~/.dotnet/tools/flock"))
    p.add_argument("--timeout", type=int, default=2400)
    p.add_argument("--show", type=int, default=20)
    p.add_argument("--out")
    sys.exit(Compare(p.parse_args()).main())
