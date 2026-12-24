using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class MachineRegistryTests
{
    [Fact]
    public void Machines_updated_in_parallel_are_all_recorded_and_no_temporary_file_stays()
    {
        var dir = Directory.CreateTempSubdirectory("flock-registry-");
        try
        {
            var fleetFile = Path.Combine(dir.FullName, "fleet.json");
            Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i => MachineRegistry.Upsert(fleetFile, new RegisteredMachine($"m{i % 20:00}", "u@h")));
            Assert.Equal(20, MachineRegistry.Load(fleetFile).Count);
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Environments_are_looked_for_on_every_known_machine_and_here()
    {
        RegisteredMachine[] machines = [new("server", "me@server"), new("desktop", "me@desktop")];
        Assert.Equal(["desktop", "server", "local"], EnvCommand.WithHere([new HostConfig("desktop", "me@d", 2)], machines).Select(h => h.Name));
        Assert.Equal(["this"], EnvCommand.WithHere([new HostConfig("this", null, 1)], []).Select(h => h.Name)); // hosts.json has it already
        Assert.True(Assert.Single(EnvCommand.WithHere([], [])).IsLocal);
    }
}
