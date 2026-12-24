namespace Flock;

/// <summary>
/// Writes a file whole or not at all: beside it first, then renamed over it. The temporary name is unique, since machines are
/// updated in parallel by one process and two flock commands may work in one repository; the last writer wins.
/// </summary>
public static class AtomicFile
{
    public static void Write(string path, string text)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            File.Delete(tmp);
            throw;
        }
    }
}
