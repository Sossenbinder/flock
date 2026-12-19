namespace Flock.Fleet.Tests;

/// <summary>Hard limit for every async test: a hung test fails instead of holding CI until the job timeout.</summary>
internal static class TestTimeout
{
    public const int Ms = 120_000;
}
