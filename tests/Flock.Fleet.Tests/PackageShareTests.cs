using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class PackageShareTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string Package(string packages, string id, string version, bool tool = false)
    {
        var dir = Path.Combine(packages, id, version);
        Directory.CreateDirectory(Path.Combine(dir, "lib", "net10.0"));
        File.WriteAllText(Path.Combine(dir, $"{id}.{version}.nupkg"), $"nupkg {id} {version} {Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(dir, "lib", "net10.0", $"{id}.dll"), $"dll {id}");
        File.WriteAllText(Path.Combine(dir, ".nupkg.metadata"), "{}");
        if (tool && !OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(dir, "tool.sh"), "#!/bin/sh\n");
            File.SetUnixFileMode(Path.Combine(dir, "tool.sh"), (UnixFileMode)0b111_101_101);
        }
        return dir;
    }

    private const string Assets = """
        {
          "libraries": {
            "Newtonsoft.Json/13.0.3": { "type": "package", "path": "newtonsoft.json/13.0.3" },
            "My.Lib/1.0.0": { "type": "project", "path": "../My.Lib/My.Lib.csproj" }
          },
          "project": { "frameworks": { "net10.0": { "downloadDependencies": [
            { "name": "Microsoft.AspNetCore.App.Ref", "version": "[10.0.1, 10.0.1]" } ] } } }
        }
        """;

    [Fact]
    public void An_assets_file_names_its_package_folders_and_packs_but_not_projects()
    {
        Assert.Equal(["newtonsoft.json/13.0.3", "microsoft.aspnetcore.app.ref/10.0.1"], PackageShare.FromAssets(Assets));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_peer_gets_the_folders_it_lacks_whole_and_with_their_modes()
    {
        var (aPackages, bPackages) = (_dir.Combine("a", "nuget"), _dir.Combine("b", "nuget"));
        var before = PackageShare.Installed(aPackages);
        Package(aPackages, "newtonsoft.json", "13.0.3");
        Package(aPackages, "microsoft.aspnetcore.app.ref", "10.0.1");
        Package(aPackages, "some.sdk", "1.0.0", tool: true); // appeared during the build, in no assets file
        Package(aPackages, "unrelated", "2.0.0");
        var wt = _dir.Combine("a", "wt-0");
        Directory.CreateDirectory(Path.Combine(wt, "Tests", "obj"));
        File.WriteAllText(Path.Combine(wt, "Tests", "obj", "project.assets.json"), Assets);
        before.Add("unrelated/2.0.0"); // there before the build: not this repository's

        var a = new ContentStore(_dir.Combine("a", "store"));
        var manifest = PackageShare.Record(a, aPackages, "Repo", wt, before);
        Assert.Equal(["microsoft.aspnetcore.app.ref/10.0.1", "newtonsoft.json/13.0.3", "some.sdk/1.0.0"],
            manifest.Entries.Select(e => PackageShare.FolderOf(e.Path)).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(manifest.Id, PackageShare.Offered(a, "Repo"));
        Assert.Null(PackageShare.Offered(a, "Other"));
        Assert.Null(PackageShare.Offered(a, "../x"));
        if (!OperatingSystem.IsWindows())
        {
            // Hard-linked into the store: no second copy.
            var nupkg = Path.Combine(aPackages, "newtonsoft.json", "13.0.3", "newtonsoft.json.13.0.3.nupkg");
            var links = (await Cli.Wrap("stat").WithArguments(["-c", "%h", nupkg]).ExecuteBufferedAsync()).StandardOutput.Trim();
            Assert.Equal("2", links);
        }

        // Machine b already has one of them, and a folder a restore left half-done.
        Package(bPackages, "newtonsoft.json", "13.0.3");
        var half = Path.Combine(bPackages, "some.sdk", "1.0.0");
        Directory.CreateDirectory(half);
        File.WriteAllText(Path.Combine(half, "partial"), "x");
        var b = new ContentStore(_dir.Combine("b", "store"));
        var missing = PackageShare.Missing(manifest, bPackages);
        Assert.Equal(["microsoft.aspnetcore.app.ref/10.0.1"], missing);
        foreach (var e in manifest.Entries)
        {
            var data = a.ReadAll(e.Id);
            b.Put("peer-a", [ContentChunk.Pack(e.Id, 0, data.Length, data)]);
        }
        var bytes = PackageShare.Install(b, bPackages, manifest, missing);
        Assert.True(bytes > 0);
        Assert.Empty(PackageShare.Missing(manifest, bPackages));
        // A folder a restore is still writing (no .nupkg.metadata yet) is NuGet's: never touched.
        Assert.True(File.Exists(Path.Combine(half, "partial")));
        Assert.False(File.Exists(Path.Combine(half, ".nupkg.metadata")));
        var refPack = Path.Combine(bPackages, "microsoft.aspnetcore.app.ref", "10.0.1");
        Assert.Equal("dll microsoft.aspnetcore.app.ref", File.ReadAllText(Path.Combine(refPack, "lib", "net10.0", "microsoft.aspnetcore.app.ref.dll")));
        if (!OperatingSystem.IsWindows())
        {
            // Installed as hard links to the store's blobs: no second copy.
            var links = (await Cli.Wrap("stat").WithArguments(["-c", "%h", Path.Combine(refPack, ".nupkg.metadata")]).ExecuteBufferedAsync()).StandardOutput.Trim();
            Assert.Equal("2", links);
        }
        // Its own newtonsoft.json was kept as it was.
        Assert.StartsWith("nupkg newtonsoft.json", File.ReadAllText(Path.Combine(bPackages, "newtonsoft.json", "13.0.3", "newtonsoft.json.13.0.3.nupkg")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(bPackages, "microsoft.aspnetcore.app.ref"), "*.flock-*"));

        // The offered blobs survive a store collection.
        var keep = PackageShare.Referenced(a).ToHashSet();
        Assert.Contains(manifest.Id, keep);
        Assert.Superset(manifest.Entries.Select(e => e.Id).ToHashSet(), keep);
    }

    [Fact]
    public void Linked_blobs_survive_a_collection_while_recently_added_and_asking_never_touches_the_package_file()
    {
        var packages = _dir.Combine("nuget");
        var dir = Package(packages, "pkg", "1.0.0");
        var dll = Path.Combine(dir, "lib", "net10.0", "pkg.dll");
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(dll, old);
        var store = new ContentStore(_dir.Combine("store"));
        var id = store.AddLinked(dll);
        // The blob is the package file itself (same inode, a timestamp years old), not yet in any offered manifest.
        Assert.Equal(0, store.Collect(new HashSet<string>(), TimeSpan.FromDays(1)));
        Assert.True(store.Has(id));
        Assert.Empty(store.Missing([id]));
        Assert.Equal(old, File.GetLastWriteTimeUtc(dll));
    }

    [Fact]
    public void A_folder_with_a_symlink_is_not_offered_and_a_peers_odd_paths_are_ignored()
    {
        var packages = _dir.Combine("nuget");
        var dir = Package(packages, "linky", "1.0.0");
        if (!OperatingSystem.IsWindows())
            File.CreateSymbolicLink(Path.Combine(dir, "lib", "link.dll"), "net10.0/linky.dll");
        var store = new ContentStore(_dir.Combine("store"));
        if (!OperatingSystem.IsWindows())
            Assert.Empty(PackageShare.Publish(store, packages, ["linky/1.0.0"]).Entries);
        var id = new string('a', 40);
        var odd = new Manifest([new ManifestEntry("toplevel.txt", ManifestEntry.File, id, 1), new ManifestEntry("p/1/f", ManifestEntry.File, id, 1)]);
        Assert.Equal(["p/1"], PackageShare.Missing(odd, _dir.Combine("other")));
    }

    [Fact]
    public void A_reused_environments_apphost_counts_through_its_deps_json()
    {
        var packages = _dir.Combine("nuget");
        var store = new ContentStore(_dir.Combine("store"));
        var wt = _dir.Combine("repo", "wt-0");
        Directory.CreateDirectory(wt);
        Package(packages, "aspire.hosting", "13.0.0");
        var bin = _dir.Combine("repo", "env", "abc123", "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "AppHost.deps.json"), """
            { "libraries": { "Aspire.Hosting/13.0.0": { "type": "package", "path": "aspire.hosting/13.0.0" },
                             "AppHost/1.0.0": { "type": "project" } } }
            """);
        // Installed before this build (the environment was reused), and in no assets file of the worktree.
        var m = PackageShare.Record(store, packages, "Repo", wt, PackageShare.Installed(packages), _dir.Combine("repo", "env"));
        Assert.Contains(m.Entries, e => e.Path.StartsWith("aspire.hosting/13.0.0/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_later_build_keeps_what_earlier_builds_recorded_while_it_is_installed()
    {
        var packages = _dir.Combine("nuget");
        var store = new ContentStore(_dir.Combine("store"));
        var wt = _dir.Combine("wt");
        Directory.CreateDirectory(wt);
        var before = PackageShare.Installed(packages);
        Package(packages, "first.sdk", "1.0.0");
        PackageShare.Record(store, packages, "Repo", wt, before);
        // Second build: nothing new appeared, yet the SDK package is still this repository's.
        var again = PackageShare.Record(store, packages, "Repo", wt, PackageShare.Installed(packages));
        Assert.Contains(again.Entries, e => e.Path.StartsWith("first.sdk/1.0.0/", StringComparison.Ordinal));
        Assert.Equal(["first.sdk/1.0.0"], File.ReadAllLines(PackageShare.ListPath(store, "Repo")));
    }
}

public sealed class ToolShareTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("~/.cache/ms-playwright/chromium_headless_shell-1248", true)]
    [InlineData("~/.cache/ms-playwright/chromium-1248/", true)]
    [InlineData("~/.cache/ms-playwright/chromium_headless_shell-*", false)]
    [InlineData("~/.cache/ms-playwright/../../.ssh", false)]
    [InlineData("~/.ssh", false)]
    [InlineData("ffmpeg", false)]
    [InlineData("/home/x/.cache/ms-playwright/chromium-1", false)]
    public void Only_a_named_playwright_cache_folder_is_shared(string requirement, bool shared) =>
        Assert.Equal(shared, ToolShare.Folder(requirement, "/home/u") is not null);

    [Fact]
    public void A_browser_folder_is_offered_once_complete_and_installed_whole_on_another_machine()
    {
        var (homeA, homeB) = (_dir.Combine("a"), _dir.Combine("b"));
        const string requirement = "~/.cache/ms-playwright/chromium_headless_shell-1248";
        var dir = Path.Combine(homeA, ".cache", "ms-playwright", "chromium_headless_shell-1248");
        Directory.CreateDirectory(Path.Combine(dir, "chrome-headless-shell-linux64"));
        File.WriteAllText(Path.Combine(dir, "chrome-headless-shell-linux64", "chrome-headless-shell"), "elf");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(dir, "chrome-headless-shell-linux64", "chrome-headless-shell"), (UnixFileMode)0b111_101_101);
        var a = new ContentStore(_dir.Combine("a-store"));
        // An install still in progress (no marker) is not offered.
        Assert.Null(ToolShare.Offer(a, homeA, requirement));
        File.WriteAllText(Path.Combine(dir, "INSTALLATION_COMPLETE"), "");
        var id = ToolShare.Offer(a, homeA, requirement);
        Assert.NotNull(id);
        Assert.Equal(id, ToolShare.Offer(a, homeA, requirement));

        var b = new ContentStore(_dir.Combine("b-store"));
        var manifest = Manifest.Parse(a.ReadAll(id!));
        foreach (var e in manifest.Entries)
        {
            var data = a.ReadAll(e.Id);
            b.Put("peer-a", [ContentChunk.Pack(e.Id, 0, data.Length, data)]);
        }
        Assert.True(ToolShare.Install(b, homeB, requirement, manifest) > 0);
        var installed = Path.Combine(homeB, ".cache", "ms-playwright", "chromium_headless_shell-1248");
        // Once there, it is never replaced (a test may be running that browser).
        File.WriteAllText(Path.Combine(installed, "mine"), "x");
        Assert.Equal(0, ToolShare.Install(b, homeB, requirement, manifest));
        Assert.True(File.Exists(Path.Combine(installed, "mine")));
        Assert.True(File.Exists(Path.Combine(installed, "INSTALLATION_COMPLETE")));
        if (!OperatingSystem.IsWindows())
            Assert.True((File.GetUnixFileMode(Path.Combine(installed, "chrome-headless-shell-linux64", "chrome-headless-shell")) & UnixFileMode.UserExecute) != 0);
        Assert.Contains(manifest.Entries[0].Id, PackageShare.Referenced(a));
    }

    [Fact]
    public void A_browser_for_another_processor_is_not_installed()
    {
        var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        string Program(string name, byte machine)
        {
            var path = _dir.Combine(name);
            File.WriteAllBytes(path, [0x7f, (byte)'E', (byte)'L', (byte)'F', .. new byte[14], machine, 0, 1, 2, 3]);
            return path;
        }
        Assert.Equal(!arm, ToolShare.RunsHere(Program("x64", 0x3e)));
        Assert.Equal(arm, ToolShare.RunsHere(Program("arm64", 0xb7)));
        File.WriteAllText(_dir.Combine("script"), "#!/bin/sh\necho this is not a program of any processor\n");
        Assert.True(ToolShare.RunsHere(_dir.Combine("script")));
        File.WriteAllText(_dir.Combine("empty"), "");
        Assert.True(ToolShare.RunsHere(_dir.Combine("empty")));
    }
}
