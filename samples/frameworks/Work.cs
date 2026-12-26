/// <summary>Stand-in for integration tests: they wait, and one is flaky.</summary>
internal static class Work
{
    private const int Seconds = 2;

    public static Task Wait() => Task.Delay(TimeSpan.FromSeconds(Seconds));

    /// <summary>
    /// False in the first attempt of a shard, true in its retry and under a plain <c>dotnet test</c>: flock names every attempt in
    /// <c>FLOCK_SHARD_ID</c> (docs/warm-env.md), which ends in a1, a2, …
    /// </summary>
    public static bool SecondTry => Environment.GetEnvironmentVariable("FLOCK_SHARD_ID")?.EndsWith("a1", StringComparison.Ordinal) != true;
}
