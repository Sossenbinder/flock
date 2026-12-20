using System.Security.Cryptography;
using System.Text;

namespace Flock.Fleet;

/// <summary>
/// The id of a file's content: git's blob id, SHA-1 of <c>"blob &lt;length&gt;\0"</c> followed by the bytes. The client gets
/// it for free from the snapshot's tree; an agent computes it here, without git, to check what it received.
/// </summary>
public static class ContentId
{
    public const int Length = 40;

    public static bool IsValid(string? id)
    {
        if (id is not { Length: Length })
            return false;
        foreach (var c in id)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        return true;
    }

    public static string Of(ReadOnlySpan<byte> data)
    {
        using var hash = Start(data.Length);
        hash.AppendData(data);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The id of a file on disk; of a symlink, the id of its target path (as git stores it).</summary>
    public static string OfFile(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is { } target)
            return Of(Encoding.UTF8.GetBytes(target));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        return Of(stream, stream.Length);
    }

    public static string Of(Stream stream, long length)
    {
        using var hash = Start(length);
        var buffer = new byte[1 << 16];
        long total = 0;
        int n;
        while ((n = stream.Read(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            total += n;
        }
        if (total != length)
            throw new IOException($"expected {length} bytes, read {total}");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static IncrementalHash Start(long length)
    {
#pragma warning disable CA5350 // git's object id: SHA-1 names content here; it does not protect it (mutual TLS does).
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
#pragma warning restore CA5350
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {length}\0"));
        return hash;
    }
}
