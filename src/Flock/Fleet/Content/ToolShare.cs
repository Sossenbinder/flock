namespace Flock.Fleet;

/// <summary>
/// A Playwright browser from a peer instead of Playwright's CDN (docs/architecture.md, "Networking"). A run that requires one
/// (<c>~/.cache/ms-playwright/&lt;browser&gt;-&lt;build&gt;</c>, <see cref="ToolInstaller.PlaywrightBrowser"/>) gets it
/// copied from a machine that has that exact folder, before the agent would install it with Playwright's CLI. Only
/// Playwright cache folders are offered: a requirement comes from the repository, and a peer must not hand out any other
/// part of its home.
/// </summary>
public static class ToolShare
{
    /// <summary>The folder a requirement names on this machine, or null when it is not a shareable Playwright folder.</summary>
    public static string? Folder(string requirement, string home)
    {
        if (ToolInstaller.PlaywrightBrowser(requirement) is null || requirement.IndexOfAny(ToolCheck.GlobChars) >= 0
            || !requirement.StartsWith("~/.cache/ms-playwright/", StringComparison.Ordinal))
            return null;
        var name = requirement.TrimEnd('/')["~/.cache/ms-playwright/".Length..];
        if (name.Length == 0 || name.Contains('/') || name is "." or "..")
            return null;
        return Path.Combine(home, ".cache", "ms-playwright", name);
    }

    /// <summary>
    /// The manifest id of the folder <paramref name="requirement"/> names, when it is complete here (Playwright's
    /// INSTALLATION_COMPLETE marker); made once and kept in the store (an installed browser does not change).
    /// </summary>
    public static string? Offer(ContentStore store, string home, string requirement)
    {
        if (Folder(requirement, home) is not { } dir || !File.Exists(Path.Combine(dir, "INSTALLATION_COMPLETE")))
            return null;
        var cache = Path.Combine(store.Root, "tools", Path.GetFileName(dir) + ".manifest");
        if (File.Exists(cache) && File.ReadAllText(cache).Trim() is var known && store.Has(known)
            && Manifest.Parse(store.ReadAll(known)).Entries.All(e => store.Has(e.Id)))
            return known;
        if (PackageShare.FolderEntries(store, dir, Path.GetFileName(dir)) is not { } entries)
            return null;
        var id = store.AddBytes(new Manifest(entries).Serialize());
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, id);
        return id;
    }

    /// <summary>Writes the folder of a manifest made by <see cref="Offer"/> into this machine's Playwright cache.</summary>
    public static long Install(ContentStore store, string home, string requirement, Manifest manifest) =>
        Folder(requirement, home) is { } dir ? PackageShare.InstallFolder(store, manifest, Path.GetFileName(dir), dir) : 0;
}
