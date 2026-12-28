using System.Diagnostics;
using System.Net;
using Flock.Fleet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Runtime;

namespace Flock.Fleet.Tests;

public sealed class SteadyTimeTests
{
    [Fact]
    public void Goes_on_when_the_clock_is_set_back_and_follows_it_ahead()
    {
        var clock = new DateTimeOffset(2026, 12, 28, 16, 0, 0, TimeSpan.Zero);
        var stamp = Stopwatch.Frequency;
        var time = new SteadyTime(() => clock, () => stamp);
        void Pass(TimeSpan t, TimeSpan set = default)
        {
            clock += t + set;
            stamp += (long)(t.TotalSeconds * Stopwatch.Frequency);
        }

        var start = time.GetUtcNow();
        Pass(TimeSpan.FromSeconds(10), set: TimeSpan.FromMinutes(-7));
        Assert.Equal(start + TimeSpan.FromSeconds(5), time.GetUtcNow());
        Pass(TimeSpan.FromSeconds(60));
        Assert.Equal(start + TimeSpan.FromSeconds(35), time.GetUtcNow());
        Assert.True(time.TooFarAhead);
        Pass(TimeSpan.FromSeconds(1), set: TimeSpan.FromMinutes(7)); // put right
        Assert.Equal(start + TimeSpan.FromSeconds(71), time.GetUtcNow());
        Assert.False(time.TooFarAhead);
        Pass(TimeSpan.FromMinutes(1), set: TimeSpan.FromMinutes(-1));
        time.GetUtcNow();
        Pass(TimeSpan.FromMinutes(2)); // the clock has caught up
        Assert.Equal(clock, time.GetUtcNow());
        Pass(TimeSpan.Zero, set: TimeSpan.FromHours(8)); // the machine slept
        Assert.Equal(clock, time.GetUtcNow());
    }

    [Fact]
    public void Orleans_goes_by_it_on_agents_and_clients()
    {
        using var dir = new TempDir();
        FleetCerts.CreateCa(dir.Combine("ca"), "t");
        FleetCerts.Issue(dir.Combine("ca"), dir.Combine("tls"), "laptop", ["127.0.0.1"]);
        using var tls = FleetTls.Load(dir.Combine("tls"));
        var cfg = new FleetConfig("home", "127.0.0.1:6390", dir.Combine("tls"), "127.0.0.1");
        foreach (var agent in new[] { true, false })
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            if (agent)
                builder.UseOrleans(s => cfg.ConfigureSilo(s, tls, "laptop", IPAddress.Loopback));
            else
                builder.UseOrleansClient(c => cfg.ConfigureClient(c, tls));
            using var host = builder.Build();
            Assert.IsType<SteadyTime>(host.Services.GetRequiredService<TimeProvider>());
        }
    }

    [Fact]
    public void A_call_that_a_newer_agent_turned_down_is_told_without_the_request() =>
        Assert.Equal("The target silo is no longer active.", AgentCommand.FirstLine(new OrleansException(
            "The target silo is no longer active. The rejected message is Request [a]->[b] #1")));
}
