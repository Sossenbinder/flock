using System.CommandLine;
using System.Runtime.InteropServices;
using Flock;

var hostsOption = new Option<string?>("--hosts-file")
{
    Description = $"Hosts config (default: {Hosts.DefaultPath})",
    Recursive = true,
};

var doctor = new Command("doctor", "Check every configured host: SSH, git, dotnet SDKs and docker");
doctor.SetAction((parse, ct) => Doctor.RunAsync(parse.GetValue(hostsOption), Console.Out, Console.Error, ct));

var planOption = new Option<string>("--plan") { Description = "Shard plan JSON (docs/plan-schema.md)", Required = true };
var jsonOption = new Option<bool>("--json") { Description = "Print the summary as JSON and write summary.json" };
var hostOption = new Option<string?>("--host") { Description = "Only use these hosts (comma-separated names)" };
var busyOption = new Option<bool>("--include-busy") { Description = "Also use hosts whose load is at or above 0.75 x CPUs" };

var test = new Command("test", "Run a shard plan across the configured hosts") { planOption, jsonOption, hostOption, busyOption };
test.SetAction((parse, ct) =>
{
    var hostNames = HostNames(parse.GetValue(hostOption));
    var options = new TestRunOptions(
        parse.GetValue(planOption)!,
        parse.GetValue(jsonOption),
        hostNames,
        parse.GetValue(busyOption),
        parse.GetValue(hostsOption));
    return TestCommand.RunAsync(options, Console.Out, Console.Error, ct);
});

var portOption = new Option<int>("--port") { Description = "Port to listen on", DefaultValueFactory = _ => UiCommand.DefaultPort };
var lanOption = new Option<bool>("--lan") { Description = "Listen on all interfaces (0.0.0.0) instead of 127.0.0.1" };
var ui = new Command("ui", "Serve the live run view of flock test runs") { portOption, lanOption };
ui.SetAction((parse, ct) =>
    UiCommand.RunAsync(new UiOptions(parse.GetValue(portOption), parse.GetValue(lanOption)), Console.Out, Console.Error, ct));

List<string>? HostNames(string? value) =>
    value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

var envHostOption = new Option<string?>("--host") { Description = "Only these hosts (comma-separated names)" };
var envRepoOption = new Option<string?>("--repo") { Description = "Only this repo's environments (the plan's repoName; default: every repo)" };
var purgeOption = new Option<bool>("--purge") { Description = "Also remove the environment's persistent containers and their volumes" };
var envStatus = new Command("status", "Show each host's warm environments: repo, envKey, AppHost alive and ready, uptime, dashboard") { envHostOption, envRepoOption };
envStatus.SetAction((parse, ct) =>
    EnvCommand.StatusAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(envHostOption)), Console.Out, Console.Error, ct,
        repo: parse.GetValue(envRepoOption)));
var envDown = new Command("down", "Stop the warm environments' AppHosts") { envHostOption, envRepoOption, purgeOption };
envDown.SetAction((parse, ct) =>
    EnvCommand.DownAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(envHostOption)), parse.GetValue(purgeOption),
        Console.Out, Console.Error, ct, repo: parse.GetValue(envRepoOption)));
var env = new Command("env", "Manage the warm test environments flock keeps on each host (docs/warm-env.md)") { envStatus, envDown };

var setupHostOption = new Option<string?>("--host") { Description = "Only these hosts (comma-separated names)" };
var setupPlanOption = new Option<string?>("--plan") { Description = "Shard plan: also install the runtimes its test projects target" };
var hostsSetup = new Command("setup",
    "Make hosts ready without root: install the global.json SDK and the test projects' runtimes into ~/.dotnet, " +
    "check git, util-linux and docker, and print the commands that need root. Safe to run again.") { setupHostOption, setupPlanOption };
hostsSetup.SetAction((parse, ct) =>
    HostSetup.RunAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(setupHostOption)), parse.GetValue(setupPlanOption),
        Console.Out, Console.Error, ct));
var hostsCommand = new Command("hosts", "Manage the configured hosts") { hostsSetup };

var root = new RootCommand("flock: run a test shard plan across your own machines over SSH") { doctor, test, ui, env, hostsCommand, hostsOption };

// Ctrl-C / SIGTERM cancel the run; cleanup (killing remote process groups, deleting refs, releasing locks) then runs
// to completion. System.CommandLine's own handling would force-exit after 2 s, so it is turned off. A second
// Ctrl-C exits immediately.
using var cts = new CancellationTokenSource();
var interrupts = 0;
void OnInterrupt(PosixSignalContext ctx)
{
    if (Interlocked.Increment(ref interrupts) > 1)
        return; // default handling: terminate now
    ctx.Cancel = true;
    Console.Error.WriteLine("flock: stopping (press Ctrl-C again to exit at once, without cleanup)");
    cts.Cancel();
}
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnInterrupt);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnInterrupt);

return await root.Parse(args).InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null }, cts.Token);
