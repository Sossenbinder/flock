using System.Runtime.InteropServices;
using System.Text.Json;

namespace Flock.Fleet;

/// <summary>
/// NuGet packages from a peer instead of nuget.org (docs/fleet-design.md, "Networking"). After a machine built a repository it
/// knows which package folders (<c>&lt;id&gt;/&lt;version&gt;</c> in its global packages folder) that repository uses:
/// the libraries and download dependencies of every <c>obj/project.assets.json</c>, plus the folders that appeared during
/// its builds (MSBuild SDK packages are in no assets file). It offers them as a manifest whose blobs are its packages'
/// files, hard-linked into its content store. A machine about to build the same repository copies the folders it lacks
/// from that peer and installs each one whole (a temporary folder moved into place), so restore finds them and downloads
/// only what the peer did not have.
/// </summary>
public static partial class PackageShare
{
    /// <summary>Package folders (<c>id/version</c>, lower case) that are complete in <paramref name="packagesDir"/>.</summary>
    public static HashSet<string> Installed(string packagesDir)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(packagesDir))
            return result;
        try
        {
            foreach (var id in Directory.EnumerateDirectories(packagesDir))
                foreach (var version in Directory.EnumerateDirectories(id))
                    if (File.Exists(Path.Combine(version, ".nupkg.metadata")))
                        result.Add($"{Path.GetFileName(id)}/{Path.GetFileName(version)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    /// <summary>The package folders the projects under <paramref name="worktree"/> resolved (their obj/project.assets.json).</summary>
    public static HashSet<string> UsedBy(string worktree)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(worktree))
            return result;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 12 };
        foreach (var assets in Directory.EnumerateFiles(worktree, "project.assets.json", options))
        {
            if (Path.GetFileName(Path.GetDirectoryName(assets)) != "obj")
                continue;
            try { result.UnionWith(FromAssets(File.ReadAllText(assets))); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return result;
    }

    /// <summary>
    /// The package folders the <c>*.deps.json</c> files directly in <c>&lt;envRoot&gt;/*/bin</c> name: a warm environment's
    /// AppHost, built into its own folder and not rebuilt while the environment is reused, so its obj/ may not be in the
    /// current worktree.
    /// </summary>
    public static HashSet<string> UsedByEnvironments(string envRoot)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(envRoot))
            return result;
        foreach (var bin in Directory.EnumerateDirectories(envRoot).Select(d => Path.Combine(d, "bin")).Where(Directory.Exists))
            foreach (var deps in Directory.EnumerateFiles(bin, "*.deps.json"))
            {
                try { result.UnionWith(FromAssets(File.ReadAllText(deps))); }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
        return result;
    }

    /// <summary>
    /// Libraries of type package (their <c>path</c>; an assets file and a deps.json both list them so) and each
    /// framework's download dependencies (packs).
    /// </summary>
    public static IEnumerable<string> FromAssets(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var found = new List<string>();
        if (root.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
            foreach (var lib in libraries.EnumerateObject())
                if (lib.Value.TryGetProperty("type", out var type) && type.GetString() == "package"
                    && lib.Value.TryGetProperty("path", out var path) && path.GetString() is { } p)
                    found.Add(p.ToLowerInvariant());
        if (root.TryGetProperty("project", out var project) && project.TryGetProperty("frameworks", out var frameworks)
            && frameworks.ValueKind == JsonValueKind.Object)
            foreach (var fw in frameworks.EnumerateObject())
                if (fw.Value.TryGetProperty("downloadDependencies", out var downloads) && downloads.ValueKind == JsonValueKind.Array)
                    foreach (var d in downloads.EnumerateArray())
                        if (d.TryGetProperty("name", out var name) && d.TryGetProperty("version", out var version)
                            && name.GetString() is { } n && version.GetString() is { } v)
                            // "[10.0.1, 10.0.1]": an exact range.
                            found.Add($"{n.ToLowerInvariant()}/{v.Trim('[', ']', ' ').Split(',')[0].Trim().ToLowerInvariant()}");
        return found.Where(IsFolder);
    }

    private static bool IsFolder(string folder)
    {
        var parts = folder.Split('/');
        return parts.Length == 2 && parts.All(p => p.Length > 0 && p is not "." and not ".." && !p.Contains('\\'));
    }

    /// <summary>
    /// A manifest of every file in <paramref name="folders"/> (paths relative to the packages folder), each file added to
    /// the store by hard link when it can be (no second copy on disk), else copied. Folder file lists are cached in the
    /// store's <c>packages/</c> directory: a package folder never changes once installed.
    /// </summary>
    public static Manifest Publish(ContentStore store, string packagesDir, IEnumerable<string> folders)
    {
        var entries = new List<ManifestEntry>();
        var cacheDir = Path.Combine(store.Root, "packages", "folders");
        Directory.CreateDirectory(cacheDir);
        foreach (var folder in folders.Where(IsFolder).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var dir = Path.Combine(packagesDir, folder);
            if (!File.Exists(Path.Combine(dir, ".nupkg.metadata")))
                continue;
            var cache = Path.Combine(cacheDir, folder.Replace('/', '@'));
            List<ManifestEntry>? files = null;
            if (File.Exists(cache))
            {
                try { files = Manifest.Parse(File.ReadAllBytes(cache)).Entries.ToList(); }
                catch (ManifestException) { }
            }
            if (files is not null && files.All(f => store.Has(f.Id)))
            {
                entries.AddRange(files);
                continue;
            }
            files = FolderEntries(store, dir, folder);
            if (files is null)
                continue;
            File.WriteAllBytes(cache, new Manifest(files).Serialize());
            entries.AddRange(files);
        }
        return new Manifest(entries);
    }

    /// <summary>
    /// Every file under <paramref name="dir"/> as a manifest entry under <paramref name="prefix"/>, added to the store by
    /// hard link (or copy). Null when the folder holds a symlink: it is not offered, since a copy without the link would
    /// be incomplete yet look installed.
    /// </summary>
    public static List<ManifestEntry>? FolderEntries(ContentStore store, string dir, string prefix)
    {
        var all = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList();
        if (all.Any(i => i.LinkTarget is not null))
            return null;
        var files = new List<ManifestEntry>();
        foreach (var info in all.OfType<FileInfo>())
        {
            var file = info.FullName;
            var relative = prefix + "/" + Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');
            var executable = !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0;
            files.Add(new ManifestEntry(relative, executable ? ManifestEntry.Executable : ManifestEntry.File, store.AddLinked(file), info.Length));
        }
        return files;
    }

    /// <summary>
    /// Writes the entries of <paramref name="manifest"/> under <paramref name="prefix"/>/ into <paramref name="target"/>,
    /// each file a hard link to its blob where it can be (no second copy), into a temporary folder next to it first, then
    /// moved into place. A target that exists, complete or not, is never touched: a restore or install may be writing it.
    /// Returns the bytes installed, or 0 when it installed nothing.
    /// </summary>
    public static long InstallFolder(ContentStore store, Manifest manifest, string prefix, string target)
    {
        var entries = manifest.Entries.Where(e => e.Path.StartsWith(prefix + "/", StringComparison.Ordinal)).ToList();
        if (entries.Count == 0 || Directory.Exists(target) || !entries.All(e => store.Has(e.Id)))
            return 0;
        var tmp = target + $".flock-{Guid.NewGuid():N}";
        long bytes = 0;
        try
        {
            foreach (var e in entries)
            {
                var path = Path.Combine(tmp, e.Path[(prefix.Length + 1)..]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                store.LinkOut(e.Id, path);
                if (e.Mode == ManifestEntry.Executable && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
                bytes += e.Size;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try { Directory.Move(tmp, target); }
            catch (IOException) when (Directory.Exists(target)) { return 0; } // someone else installed it meanwhile
            return bytes;
        }
        finally
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    /// <summary>The package folders of <paramref name="manifest"/> that <paramref name="packagesDir"/> does not have yet.</summary>
    public static List<string> Missing(Manifest manifest, string packagesDir) =>
        manifest.Entries.Where(IsPackageFile).Select(e => FolderOf(e.Path)).Distinct(StringComparer.Ordinal)
            .Where(f => !Directory.Exists(Path.Combine(packagesDir, f))).ToList();

    /// <summary>An entry inside a package folder (<c>id/version/…</c>); anything else in a peer's manifest is ignored.</summary>
    private static bool IsPackageFile(ManifestEntry e) => e.Path.Split('/').Length >= 3;

    public static string FolderOf(string path)
    {
        var parts = path.Split('/', 3);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : path;
    }

    /// <summary>
    /// Installs <paramref name="folders"/> from the store: each into a temporary folder next to its place, then moved
    /// there, so a restore running at the same time never sees half a package. A folder that appeared meanwhile is kept.
    /// Returns the bytes installed.
    /// </summary>
    public static long Install(ContentStore store, string packagesDir, Manifest manifest, IReadOnlyCollection<string> folders)
    {
        var wanted = folders.ToHashSet(StringComparer.Ordinal);
        long bytes = 0;
        // A folder that exists at all (complete, or a restore's work in progress) is left to NuGet.
        foreach (var folder in manifest.Entries.Where(IsPackageFile).Select(e => FolderOf(e.Path)).Distinct(StringComparer.Ordinal).Where(wanted.Contains))
            bytes += InstallFolder(store, manifest, folder, Path.Combine(packagesDir, folder));
        return bytes;
    }

    /// <summary>
    /// After a build of <paramref name="repo"/>: records the folders it used (assets files, folders new since
    /// <paramref name="before"/>, and what earlier builds recorded, as far as they are still installed), and offers them
    /// as a manifest. Returns the manifest.
    /// </summary>
    public static Manifest Record(ContentStore store, string packagesDir, string repo, string worktree, IReadOnlySet<string> before,
        string? envRoot = null)
    {
        var installed = Installed(packagesDir);
        var used = UsedBy(worktree);
        if (envRoot is not null)
            used.UnionWith(UsedByEnvironments(envRoot));
        used.UnionWith(installed.Where(f => !before.Contains(f)));
        var list = ListPath(store, repo);
        if (File.Exists(list))
            used.UnionWith(File.ReadAllLines(list).Where(IsFolder));
        used.IntersectWith(installed);
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        File.WriteAllLines(list, used.Order(StringComparer.Ordinal));
        var manifest = Publish(store, packagesDir, used);
        var id = store.AddBytes(manifest.Serialize());
        File.WriteAllText(ManifestPath(store, repo), id);
        return manifest;
    }

    /// <summary>The manifest id this machine offers for <paramref name="repo"/>, when its blob is still in the store.</summary>
    public static string? Offered(ContentStore store, string repo)
    {
        if (!PlanParser.SafeName().IsMatch(repo))
            return null;
        try
        {
            var path = ManifestPath(store, repo);
            // Offered only while every blob is still there (a collection may have taken some).
            return File.Exists(path) && File.ReadAllText(path).Trim() is var id && store.Has(id)
                && Manifest.Parse(store.ReadAll(id)).Ids.All(store.Has) ? id : null;
        }
        catch (Exception ex) when (ex is IOException or ManifestException) { return null; }
    }

    /// <summary>
    /// Every blob the offered package and tool manifests name (<see cref="ToolShare"/>): a store collection keeps them
    /// (hard links cost no space).
    /// </summary>
    public static IEnumerable<string> Referenced(ContentStore store)
    {
        var files = new[] { "packages", "tools" }.Select(d => Path.Combine(store.Root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.manifest")).ToList();
        foreach (var file in files)
        {
            Manifest? m = null;
            var id = "";
            try
            {
                id = File.ReadAllText(file).Trim();
                if (store.Has(id))
                    m = Manifest.Parse(store.ReadAll(id));
            }
            catch (Exception ex) when (ex is IOException or ManifestException) { }
            if (m is null)
                continue;
            yield return id;
            foreach (var e in m.Entries)
                yield return e.Id;
        }
    }

    /// <summary>Where a machine keeps the package folders it knows a repository uses, and the manifest it offers for them.</summary>
    public static string ListPath(ContentStore store, string repo) => Path.Combine(store.Root, "packages", $"{repo}.list");

    public static string ManifestPath(ContentStore store, string repo) => Path.Combine(store.Root, "packages", $"{repo}.manifest");
}
