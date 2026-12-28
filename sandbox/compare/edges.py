#!/usr/bin/env python3
"""Two small repositories with what flock once got wrong, or would if a test framework changed: compare.py has to say SAME for both.

    edges.py /some/new/directory [options of compare.py]"""
import os, subprocess, sys

NUNIT = '<PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.1" /><PackageReference Include="NUnit" Version="4.4.0" /><PackageReference Include="NUnit3TestAdapter" Version="6.0.0" />'
XUNIT = '<PackageReference Include="xunit.v3" Version="3.2.2" />'
PROJECT = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>{}</OutputType><NoWarn>$(NoWarn);xUnit1001;xUnit1042</NoWarn></PropertyGroup><ItemGroup>{}</ItemGroup></Project>\n'
PLAIN = "".join(f"public class Plain{i} {{ [TEST] public void Passes() {{ }} }}\n" for i in range(4))

REPOSITORIES = {
    # Green. NUnit: names no XML can hold, fixtures its filters cannot name, explicit tests that fail when they run.
    "nunit": {
        "Tests/Tests.csproj": PROJECT.format("Library", NUNIT),
        "Tests/Plain.cs": "using NUnit.Framework;\n" + PLAIN.replace("TEST", "Test"),
        "Tests/Odd.cs": r'''using NUnit.Framework;
public class Characters {
    [TestCase("plain")] [TestCase("\u0001")] [TestCase("\u001b[0m")] [TestCase("\uffff")] [TestCase('\u0002')] [TestCase("a\r\nb")] [TestCase("a|b&c=(d)")]
    public void Any(object value) { }
}
[TestFixture(TestName = "Fast path")] public class Named { [Test] public void Passes() { } }
[TestFixture("say \"hi\"")] [TestFixture("a b")] public class Quoted { public Quoted(string s) { } [Test] public void Passes() { } }
[TestFixture(typeof(int))] [TestFixture(typeof(string))] public class Generic<T> { [Test] public void Passes() { } public class Nested { [Test] public void Passes() { } } }
''',
        "Tests/Explicit.cs": '''using NUnit.Framework;
public class ByHand { [Test, Explicit] public void Not_run() => Assert.Fail("an explicit test ran"); }
[Explicit] public class AlsoByHand { [Test] public void Not_run() => Assert.Fail("an explicit test ran"); }
''',
        "Tests/Alias.cs": '''using NUnit.Framework;
using Manual = NUnit.Framework.ExplicitAttribute;
public class ByAnotherName { [Test, Manual] public void Not_run() => Assert.Fail("an explicit test ran"); }
''',
    },
    # Red. xUnit v3 3.2 on Microsoft.Testing.Platform says so only without a results file.
    "xunit-v3": {
        "global.json": '{ "test": { "runner": "Microsoft.Testing.Platform" } }\n',
        "Tests/Tests.csproj": PROJECT.format("Exe", XUNIT),
        "Tests/Plain.cs": "using Xunit;\n" + PLAIN.replace("TEST", "Fact"),
        "Tests/Odd.cs": '''using System.Collections.Generic;
using Xunit;
public class WithoutData {
    public static IEnumerable<object[]> None() { yield break; }
    [Theory, MemberData(nameof(None))] public void Never_runs(int i) => Assert.Equal(1, i);
}
''',
    },
}


def main():
    root = os.path.abspath(sys.argv[1])
    os.makedirs(root)
    ends = []
    for name, files in REPOSITORIES.items():
        repo = os.path.join(root, name)
        for path, text in {**files, ".gitignore": "bin/\nobj/\n", "all.slnx": '<Solution><Project Path="Tests/Tests.csproj" /></Solution>\n'}.items():
            os.makedirs(os.path.dirname(os.path.join(repo, path)), exist_ok=True)
            with open(os.path.join(repo, path), "w") as f:
                f.write(text)
        git = ["git", "-C", repo, "-c", "user.name=t", "-c", "user.email=t@localhost"]
        subprocess.run([*git, "init", "-q"], check=True)
        subprocess.run([*git, "add", "-A"], check=True)
        subprocess.run([*git, "commit", "-qm", "x"], check=True)
        ends.append(subprocess.run([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "compare.py"), repo, "--baseline", "1", *sys.argv[2:]]).returncode)
    return max(ends)


sys.exit(main())
