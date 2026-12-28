#!/usr/bin/env python3
"""Random changes to a small solution; after each one, `flock test` must report what `dotnet test` reports in a fresh copy of the tree.

    steps.py DIR [--steps 30] [--seed N] [--minutes M] [--fleet] [--frameworks net10.0,…] [--disturb 'command'...] [--often 0.15] [--may-fail]

Everything a build can get wrong is part of a test's name: constants compiled into another project, embedded resources, copied
files, symlink targets, package versions, properties. So an old value shows as another test, whether or not a test fails.
The steps: edit, undo, rename, delete, touch, older timestamps, same timestamp, branches, stash, commits, package versions,
Directory.Build.props, resources, symlinks, projects and frameworks added and removed, code that does not compile; and between them
runs cancelled or killed half-way and the --disturb commands (an agent restarted or killed; break.sh has more).
With --may-fail a run during a --disturb command may also end red without a red test; it may not be green with another result, or
hang, and the next run has to be right again.
Ends at the first difference with status 1. The same seed gives the same steps (the moment of a cancel is a time, so it may differ)."""
import argparse, os, random, re, shutil, signal, subprocess, sys, time
import xml.sax.saxutils as X
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import compare

FRAMEWORKS = ["net10.0", "net9.0", "net8.0"]
FINGERPRINT = '''using System.Reflection;
public class Values
{
    public static IEnumerable<object[]> All()
    {
        foreach (var (k, v) in Uses.All) yield return [k, v];
        var here = typeof(Values).Assembly;
        foreach (var m in here.GetCustomAttributes<AssemblyMetadataAttribute>().Where(m => m.Key == "Mark")) yield return ["mark", m.Value ?? ""];
        yield return ["package", typeof(Newtonsoft.Json.JsonConvert).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version];
        foreach (var a in here.GetReferencedAssemblies().Where(a => a.Name!.StartsWith("Lib")).Select(Assembly.Load).Append(here))
            foreach (var r in a.GetManifestResourceNames().Order())
                yield return [a.GetName().Name + " " + r, new StreamReader(a.GetManifestResourceStream(r)!).ReadToEnd().Trim()];
        var data = Path.Combine(AppContext.BaseDirectory, "data");
        if (Directory.Exists(data))
            foreach (var f in Directory.GetFiles(data, "*", SearchOption.AllDirectories).Order())
                yield return [Path.GetRelativePath(data, f), File.ReadAllText(f).Trim()];
    }
    [Theory, MemberData(nameof(All))] public void Is(string what, string value) => Assert.NotEqual("", what + value);
}
'''


class Repo:
    def __init__(self, root, rng):
        self.root, self.r, self.n = root, rng, 0

    def path(self, *p): return os.path.join(self.root, *p)
    def git(self, *a): return subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", *a], cwd=self.root, capture_output=True, text=True)
    def word(self): self.n += 1; return f"v{self.n}{self.r.choice('abcdefgh')}{self.r.randrange(1000)}"

    def write(self, rel, text):
        p = self.path(rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "w") as f: f.write(text)

    def read(self, rel):
        with open(self.path(rel)) as f: return f.read()

    # The tree is the only state, so branches, stashes and undos need no book-keeping here.
    def dirs(self, top): return sorted(d for d in os.listdir(self.path(top)) if [f for f in os.listdir(self.path(top, d)) if f.endswith("proj")]) if os.path.isdir(self.path(top)) else []
    def classes(self, lib): return sorted(f[:-3] for f in os.listdir(self.path("src", lib)) if re.fullmatch(r"[A-Z]\w*\.cs", f))
    def suites(self, t): return sorted(f[:-3] for f in os.listdir(self.path("tests", t)) if re.fullmatch(r"K\w*\.cs", f))

    def create(self):
        shutil.rmtree(self.root, ignore_errors=True)
        os.makedirs(self.root)
        self.git("init", "-q", "-b", "main")
        self.write(".gitignore", "bin/\nobj/\n*.ignored\n")
        self.write(".gitattributes", "* text=auto\n")
        self.write("Directory.Build.props", self.props("one"))
        self.write("shared/one.txt", "one\n"); self.write("shared/two.txt", "two\n"); self.write("shared/dir1/x.txt", "x1\n"); self.write("shared/dir2/x.txt", "x2\n")
        self.write("shared/Fingerprint.cs", FINGERPRINT)
        self.write(".flock.json", '{ "projects": { "T0": { "shards": 2 } } }\n')
        for i in range(2): self.add_lib(f"Lib{i}")
        for i in range(2): self.add_tests(f"T{i}")
        self.uses()
        self.git("add", "-A"); self.git("commit", "-qm", "start")

    def props(self, mark): return f'<Project><PropertyGroup><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><LangVersion>latest</LangVersion><Mark>{mark}</Mark></PropertyGroup></Project>\n'
    def class_text(self, lib, name, v): return f'namespace {lib}; public static class {name} {{ public const string V = "{v}"; public static string W => "{v}w"; }}\n'
    def suite_text(self, name, v, body=""): return f'public class {name} {{ [Fact] public void Is_{v}() {{ {body} }} [Fact] public void Second() {{ }} }}\n'

    def add_lib(self, lib):
        self.write(f"src/{lib}/{lib}.csproj", f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFrameworks>net8.0</TargetFrameworks></PropertyGroup>
  <ItemGroup><EmbeddedResource Include="res/**" LogicalName="%(RecursiveDir)%(Filename)" /><None Include="data/**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
</Project>\n''')
        for c in "AB": self.write(f"src/{lib}/{c}.cs", self.class_text(lib, c, self.word()))
        self.write(f"src/{lib}/res/r.txt", self.word()); self.write(f"src/{lib}/data/{lib}.txt", self.word())
        os.symlink("../../../shared/one.txt", self.path(f"src/{lib}/res/linked.txt")); os.symlink("../../../shared/dir1", self.path(f"src/{lib}/data/{lib}dir"))

    def add_tests(self, t):
        self.write(f"tests/{t}/{t}.csproj", '''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFrameworks>net10.0</TargetFrameworks><IsPackable>false</IsPackable></PropertyGroup>
  <ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" /><PackageReference Include="xunit" Version="2.9.3" /><PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
  <ItemGroup><Using Include="Xunit" /><Compile Include="../../shared/Fingerprint.cs" /><AssemblyMetadata Include="Mark" Value="$(Mark)" /></ItemGroup>
  <ItemGroup><ProjectReference Include="../../src/*/*.csproj" /></ItemGroup>
</Project>\n''')
        for i in range(3): self.write(f"tests/{t}/K{i}.cs", self.suite_text(f"K{i}", self.word()))

    def uses(self):
        """The test code that uses the libraries, for the classes there are now."""
        entries = "".join(f'        ("{l}.{c}", {l}.{c}.V), ("{l}.{c}.W", {l}.{c}.W),\n' for l in self.dirs("src") for c in self.classes(l))
        for t in self.dirs("tests"):
            self.write(f"tests/{t}/Uses.cs", "static class Uses { public static readonly (string, string)[] All = [\n" + entries + "    ]; }\n")

    # ---------------------------------------------------------- steps

    def any_class(self):
        lib = self.r.choice(self.dirs("src"))
        c = self.r.choice(self.classes(lib) or [None])
        return (lib, c) if c else None

    def any_file(self, pattern=r"\.(cs|txt)$"):
        files = sorted(f for f in self.git("ls-files", "-co", "--exclude-standard", "-z").stdout.split("\0") if f and re.search(pattern, f) and os.path.isfile(self.path(f)) and not os.path.islink(self.path(f)))
        return self.r.choice(files) if files else None

    def edit_class(self, keep_time=False):
        at = self.any_class()
        if not at: return None
        rel = f"src/{at[0]}/{at[1]}.cs"
        s = os.stat(self.path(rel))
        self.write(rel, self.class_text(*at, self.word()))
        if keep_time: os.utime(self.path(rel), ns=(s.st_atime_ns, s.st_mtime_ns))
        return rel
    def edit_class_same_time(self): return self.edit_class(True)
    def edit_suite(self):
        t = self.r.choice(self.dirs("tests")); k = self.r.choice(self.suites(t) or ["K0"])
        self.write(f"tests/{t}/{k}.cs", self.suite_text(k, self.word(), self.r.choice(["", "", "", 'Assert.Fail("on purpose");']))); return f"{t}/{k}"
    def add_class(self):
        lib = self.r.choice(self.dirs("src")); c = "N" + self.word(); self.write(f"src/{lib}/{c}.cs", self.class_text(lib, c, self.word())); self.uses(); return f"{lib}/{c}"
    def add_suite(self):
        t = self.r.choice(self.dirs("tests")); k = "K" + self.word(); self.write(f"tests/{t}/{k}.cs", self.suite_text(k, self.word())); return f"{t}/{k}"
    def delete_class(self):
        at = self.any_class()
        if not at: return None
        os.remove(self.path(f"src/{at[0]}/{at[1]}.cs")); self.uses(); return f"{at}"
    def delete_used_class(self):  # does not compile, unless put back by a later step
        at = self.any_class()
        if not at or self.r.random() < 0.6: return None
        os.remove(self.path(f"src/{at[0]}/{at[1]}.cs")); return f"{at}, still used"
    def repair(self):
        for t in self.dirs("tests"): f = f"tests/{t}/{t}.csproj"; self.write(f, self.read(f).replace('"13.0.2"', '"13.0.3"'))
        self.uses(); return "test code matches the libraries"
    def delete_suite(self):
        t = self.r.choice(self.dirs("tests")); ks = self.suites(t)
        if len(ks) < 2: return None
        k = self.r.choice(ks); os.remove(self.path(f"tests/{t}/{k}.cs")); return f"{t}/{k}"
    def rename_file(self):  # the same content under another name, with its old timestamp
        f = self.any_file(r"^(tests/T\d+/K|src/Lib\d+/[A-Z])\w*\.cs$")
        if not f: return None
        new = f[:-3] + "x.cs" if not f.endswith("x.cs") else f[:-4] + ".cs"
        if os.path.exists(self.path(new)): return None
        os.rename(self.path(f), self.path(new)); return f"{f} -> {new}"
    def swap_files(self):  # two files trade contents and keep their timestamps
        a, b = self.any_file(r"^src/Lib\d+/data/.*txt$"), self.any_file(r"^shared/.*txt$")
        if not a or not b: return None
        ta, tb = os.stat(self.path(a)), os.stat(self.path(b)); x, y = self.read(a), self.read(b); self.write(a, y); self.write(b, x)
        os.utime(self.path(a), ns=(ta.st_atime_ns, ta.st_mtime_ns)); os.utime(self.path(b), ns=(tb.st_atime_ns, tb.st_mtime_ns)); return f"{a} <-> {b}"
    def touch(self): f = self.any_file(); os.utime(self.path(f)); return f
    def older(self): f = self.any_file(); t = time.time() - self.r.randrange(1, 10 ** 8); os.utime(self.path(f), (t, t)); return f
    def edit_and_older(self):
        at = self.edit_class()
        if at: t = time.time() - 10 ** 7; os.utime(self.path(at), (t, t))
        return at
    def future(self): f = self.any_file(); t = time.time() + 86400; os.utime(self.path(f), (t, t)); return f
    def edit_text(self): f = self.any_file(r"\.txt$"); self.write(f, self.word()); return f
    def add_text(self): lib = self.r.choice(self.dirs("src")); f = f"src/{lib}/{self.r.choice(['res', 'data'])}/{self.word()}.txt"; self.write(f, self.word()); return f
    def delete_text(self):
        f = self.any_file(r"^src/.*\.txt$")
        if f: os.remove(self.path(f))
        return f
    def link(self):
        lib = self.r.choice(self.dirs("src")); p = self.path(f"src/{lib}/res/linked.txt")
        if os.path.lexists(p): os.remove(p)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        to = self.r.choice(["one", "two"]); os.symlink(f"../../../shared/{to}.txt", p); return f"{lib} file -> {to}"
    def link_dir(self):
        lib = self.r.choice(self.dirs("src")); p = self.path(f"src/{lib}/data/{lib}dir")
        if os.path.lexists(p): os.remove(p)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        to = self.r.choice(["dir1", "dir2"]); os.symlink(f"../../../shared/{to}", p); return f"{lib} directory -> {to}"
    def link_becomes_file(self):
        lib = self.r.choice(self.dirs("src")); p = self.path(f"src/{lib}/res/linked.txt")
        if not os.path.islink(p): return None
        os.remove(p); self.write(f"src/{lib}/res/linked.txt", self.word()); return lib
    def mark(self): self.write("Directory.Build.props", self.props(self.word())); return "Directory.Build.props"
    def package(self):
        t = self.r.choice(self.dirs("tests")); f = f"tests/{t}/{t}.csproj"; v = self.r.choice(["13.0.3", "13.0.3", "13.0.4", "13.0.4", "13.0.2"])  # 13.0.2: older than the test SDK wants, an error
        self.write(f, re.sub(r'("Newtonsoft\.Json" Version=)"[^"]+"', rf'\1"{v}"', self.read(f))); return f"{t} {v}"
    def frameworks(self):
        t = self.r.choice(self.dirs("tests")); f = f"tests/{t}/{t}.csproj"; v = ";".join(self.r.sample(FRAMEWORKS, min(len(FRAMEWORKS), self.r.choice([1, 1, 2]))))
        self.write(f, re.sub(r"<TargetFrameworks>[^<]+", "<TargetFrameworks>" + v, self.read(f))); return f"{t} {v}"
    def add_project(self):
        top, name = self.r.choice([("src", "Lib"), ("tests", "T")]); free = [i for i in range(4) if not os.path.exists(self.path(top, f"{name}{i}"))]
        if not free: return None
        (self.add_lib if top == "src" else self.add_tests)(f"{name}{free[0]}"); self.uses(); return f"{name}{free[0]}"
    def remove_project(self):
        top = self.r.choice(["src", "tests"]); all_ = self.dirs(top)
        if len(all_) < 2: return None
        d = self.r.choice(all_[1:]); shutil.rmtree(self.path(top, d)); self.uses(); return d
    def commit(self): self.git("add", "-A"); return self.git("commit", "-qm", "step").stdout or "commit"
    def undo(self):
        changed = [f for f in self.git("diff", "--name-only", "-z").stdout.split("\0") if f]
        if not changed: return None
        f = self.r.choice(changed); self.git("checkout", "--", f); return f
    def undo_all(self): self.git("reset", "-q", "--hard"); self.git("clean", "-fdq"); return "reset --hard, clean"
    def branch(self):
        names = self.git("branch", "--format=%(refname:short)").stdout.split(); self.git("add", "-A"); self.git("commit", "-qm", "before switching")
        if len(names) < 3 or self.r.random() < 0.3:
            n = f"b{self.word()}"; back = f"~{self.r.randrange(1, 3)}" if self.git("rev-parse", "-q", "--verify", "HEAD~3").returncode == 0 else ""
            self.git("switch", "-qc", n, "HEAD" + back); return f"new {n} from HEAD{back}"
        n = self.r.choice(names); self.git("switch", "-q", n); return n
    def stash(self):
        if self.git("stash", "list").stdout.strip(): r = self.git("stash", "pop"); self.git("checkout", "-q", "--theirs", ".") if r.returncode else None; self.git("reset", "-q"); return "pop"
        self.git("stash", "push", "-qu"); return "push"
    def staged_only(self):  # the index differs from the working tree: the working tree counts
        at = self.edit_class()
        if at: self.git("add", at); self.edit_class()
        return at
    def line_endings(self):  # git would make \n of them
        f = self.any_file(r"\.txt$"); self.write(f, f"{self.word()}\r\n{self.word()}\r\n"); return f
    def look_past(self):  # git says that nothing changed
        f = self.any_file(r"\.txt$"); how = self.r.choice(["--assume-unchanged", "--skip-worktree"])
        if self.git("update-index", how, "--", f).returncode: return None
        self.write(f, self.word()); return f"{f} {how}"
    def ignored(self): self.write(f"src/{self.r.choice(self.dirs('src'))}/res/{self.word()}.ignored", "not part of the tree"); return "an ignored file"
    def nothing(self): return "nothing changed"

    STEPS = {"edit_class": 5, "edit_class_same_time": 3, "edit_suite": 3, "add_class": 2, "add_suite": 2, "delete_class": 2, "delete_used_class": 1, "delete_suite": 2, "rename_file": 3, "swap_files": 2,
             "touch": 1, "older": 1, "edit_and_older": 3, "future": 1, "edit_text": 4, "add_text": 2, "delete_text": 3, "link": 3, "link_dir": 3, "link_becomes_file": 1, "mark": 2, "package": 2, "frameworks": 2,
             "add_project": 2, "remove_project": 2, "commit": 3, "undo": 5, "undo_all": 2, "branch": 4, "stash": 3, "staged_only": 1, "line_endings": 2, "look_past": 1, "nothing": 1, "repair": 1}

    def step(self):
        while True:
            name = self.r.choices(list(self.STEPS), list(self.STEPS.values()))[0]
            if (what := getattr(self, name)()) is not None:
                return f"{name}: {what.strip()}"


def fresh(repo, d):
    """dotnet test in a copy of the working tree without its ignored files: (exit code, tests)."""
    shutil.rmtree(d, ignore_errors=True)
    for f in repo.git("ls-files", "-z", "-co", "--exclude-standard").stdout.split("\0"):
        if f and os.path.lexists(repo.path(f)) and not os.path.isdir(repo.path(f)) or f and os.path.islink(repo.path(f)):
            os.makedirs(os.path.dirname(os.path.join(d, f)), exist_ok=True)
            shutil.copy2(repo.path(f), os.path.join(d, f), follow_symlinks=False)
    with open(os.path.join(d, "all.proj"), "w") as f:
        f.write('<Project><ItemGroup><P Include="tests/*/*.csproj" /></ItemGroup><Target Name="VSTest"><MSBuild Projects="@(P)" Targets="Restore" Properties="R=1" /><MSBuild Projects="@(P)" Targets="VSTest" ContinueOnError="ErrorAndContinue" Properties="VSTestLogger=trx%3BLogFilePrefix=r;VSTestResultsDirectory=$(MSBuildThisFileDirectory)out;Configuration=Release" /></Target></Project>')
    r = subprocess.run(["dotnet", "msbuild", "all.proj", "-t:VSTest", "-nologo", "-v:m"], cwd=d, capture_output=True, text=True, timeout=900)
    results = []
    out = os.path.join(d, "out")
    for f in os.listdir(out) if os.path.isdir(out) else []:
        if f.endswith(".trx"):
            results += compare.read_trx(os.path.join(out, f), [d])
    return r.returncode, results, r.stdout


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("dir"); p.add_argument("--steps", type=int, default=30); p.add_argument("--seed", type=int); p.add_argument("--minutes", type=float, default=1e9)
    p.add_argument("--fleet", action="store_true"); p.add_argument("--frameworks", default=",".join(FRAMEWORKS), help="the ones whose runtime is installed"); p.add_argument("--disturb", action="append", default=[]); p.add_argument("--often", type=float, default=0.15); p.add_argument("--may-fail", action="store_true"); p.add_argument("--flock", default=os.path.expanduser("~/.dotnet/tools/flock"))
    a = p.parse_args()
    FRAMEWORKS[:] = a.frameworks.split(",")
    seed = a.seed if a.seed is not None else random.SystemRandom().randrange(10 ** 6)
    rng, chance = random.Random(seed), random.Random(seed + 1)
    repo = Repo(os.path.abspath(a.dir), rng)
    repo.create()
    runner = compare.Compare(argparse.Namespace(checkout=repo.root, out=repo.root + ".out", solution=None, flock=a.flock, timeout=900, shards=2, framework=None))
    started, tests, broken, cancelled, failed, in_a_row = time.time(), 0, 0, 0, 0, 0
    print(f"seed {seed}", flush=True)
    for n in range(a.steps):
        if time.time() - started > a.minutes * 60:
            break
        what = [repo.step() for _ in range(rng.choice([1, 1, 2, 3]))] if n else ["the first run"]
        if in_a_row > 1: what.append("repair: " + (repo.repair() if in_a_row < 4 else repo.undo_all()))  # a tree that stays broken proves little
        disturb = stopped = ""
        if a.disturb and chance.random() < a.often:
            for command in chance.sample(a.disturb, min(len(a.disturb), chance.choice([1, 1, 2]) if a.may_fail else 1)):
                command = command.replace("WAIT", str(chance.randrange(0, 25))).replace("FOR", str(chance.choice([3, 10, 25, 60])))
                subprocess.Popen(command, shell=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL); disturb += f" [{command}]"
        mode = "--fleet" if a.fleet else "--local"
        if n and chance.random() < 0.12:
            wait = chance.uniform(0.5, 15); c = subprocess.Popen([a.flock, "test", mode], cwd=repo.root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try: c.wait(wait)
            except subprocess.TimeoutExpired:
                with_ = chance.choice([signal.SIGINT, signal.SIGINT, signal.SIGTERM, signal.SIGKILL]); c.send_signal(with_); cancelled += 1; stopped = f" [{with_.name} after {wait:.1f} s"; t = time.time()
                try: code = c.wait(150); stopped += f", exit {code} {time.time() - t:.0f} s later]"
                except subprocess.TimeoutExpired: c.kill(); print(f"step {n}: DIFFERENT: a cancelled run did not end within 150 s"); return 1
        what[-1] += stopped
        before = set(runner.runs())
        with open(repo.root + ".flock.txt", "w") as log:
            began = time.time()
            flock = subprocess.Popen([a.flock, "test", mode, "--json"], cwd=repo.root, stdout=log, stderr=subprocess.STDOUT)
            code, expected, output = fresh(repo, repo.root + ".fresh")
            try: got = flock.wait(max(1, 900 - (time.time() - began)))
            except subprocess.TimeoutExpired: flock.kill(); got = "timeout"
        new = sorted(set(runner.runs()) - before)
        results, summary, problems = runner.read_run(new[-1], compare.json.load(open(os.path.join(new[-1], "summary.json")))) if new and os.path.exists(os.path.join(new[-1], "summary.json")) else ([], None, ["no summary"])
        want, have = compare.tally(expected), compare.tally(results)
        compiles = bool(expected) and "error CS" not in output and "error NU" not in output and "error MSB" not in output
        # Of code that does not compile, only "red" has to agree: who builds which project before giving up may differ.
        lines = [f"{compare.Compare.show(t)}: fresh copy {dict(want.get(t, {}))}, flock {dict(have.get(t, {}))}" for t in sorted(set(want) | set(have), key=str) if want.get(t) != have.get(t)] if compiles else []
        if (code == 0) != (got == 0): lines.append(f"exit code: fresh copy {code}, flock {got}")
        if compiles: lines += problems
        note = ""
        # Two people share a fleet: what was done to it for the other one may end this run too, and then the run says so.
        others = a.fleet and re.search("flock: .*giving up|results cannot be read", open(repo.root + ".flock.txt", errors="replace").read())
        if lines and (disturb or others) and a.may_fail and got not in (0, "timeout"):
            out = [l for l in open(repo.root + ".flock.txt", errors="replace").read().splitlines() if l.strip()]
            said = [l for l in out if re.search(r"FAILED|flock:|dropped|lost|not here|did not", l)][-4:] or out[-4:]
            lines, failed, note = [], failed + 1, f"; red, exit {got}: " + " | ".join(l.strip()[:220] for l in said)
        tests += len(results); broken += not compiles; in_a_row = 0 if compiles else in_a_row + 1
        print(f"step {n} ({time.time() - started:.0f} s): {'; '.join(what)}{disturb}: {len(results)} tests{'' if code == 0 else ', red' if compiles else ', does not compile'}{note}{'' if not lines else ' DIFFERENT'}", flush=True)
        if lines:
            print("\n".join("  " + l for l in lines[:20])); print(f"seed {seed}, step {n}; the tree is in {repo.root}, the fresh copy in {repo.root}.fresh, flock's output in {repo.root}.flock.txt")
            if not expected: print(output[-1500:])
            return 1
    print(f"SAME: seed {seed}, {n + 1} steps, {tests} test results compared, {broken} trees that do not compile, {cancelled} runs cancelled, {failed} red because of a breakage, {(time.time() - started) / 60:.0f} minutes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
