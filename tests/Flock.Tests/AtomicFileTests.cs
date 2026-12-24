namespace Flock.Tests;

public sealed class AtomicFileTests
{
    [Fact]
    public void Writers_at_once_leave_one_whole_file()
    {
        var dir = Directory.CreateTempSubdirectory("flock-atomic-");
        try
        {
            var path = Path.Combine(dir.FullName, "cache.json");
            Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i => AtomicFile.Write(path, new string((char)('a' + i % 26), 5000)));
            Assert.Single(File.ReadAllText(path).Distinct());
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(recursive: true); }
    }
}
