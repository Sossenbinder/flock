using System.CommandLine;
using System.Runtime.InteropServices;
using Flock;

TerminalColors.Use();
Git.ForgetHook();
var hostsOption = new Option<string?>("--hosts-file")
{
    Description = $"Config of the SSH hosts (default: {CommandLineText.Short(Hosts.DefaultPath)})",
    Recursive = true,
};

var doctor = new Command("doctor", "Check this machine, or every SSH host of hosts.json: git, .NET SDKs, Docker (the fleet: flock fleet doctor)");
doctor.SetAction((parse, ct) => Doctor.RunAsync(parse.GetValue(hostsOption), Console.Out, Console.Error, ct));

var planOption = new Option<string?>("--plan") { Description = "Shard plan JSON (docs/plan-schema.md); default: made from the repository's test projects, .flock.json and earlier runs' timings" };
var jsonOption = new Option<bool>("--json") { Description = "Print the summary as JSON and write summary.json" };
var frameworkOption = new Option<string[]>("--framework", "-f") { Description = "Only these target frameworks, e.g. -f net10.0 (default: each one that runs on Linux)" };
var hostOption = new Option<string?>("--host") { Description = "Only use these machines (comma-separated names)" };
var busyOption = new Option<bool>("--include-busy") { Description = "SSH hosts: also those whose load is at or above 0.75 x CPUs" };

var fleetOption = new Option<bool>("--fleet") { Description = "Only the fleet (default: the fleet when an agent is online, else the SSH hosts, else this machine)" };
var sshOption = new Option<bool>("--ssh") { Description = "Only the SSH hosts of hosts.json" };
var localOption = new Option<bool>("--local") { Description = "Only this machine" };
var fleetFileOption = new Option<string?>("--fleet-file")
{
    Description = $"Fleet config (default: {CommandLineText.Short(Flock.Fleet.FleetConfig.DefaultPath)}); implies --fleet for flock test",
    Recursive = true,
};
var agentWaitOption = new Option<int>("--agent-wait")
{
    Description = "Fleet: give up when no agent has been in the run for this many seconds",
    DefaultValueFactory = _ => 120,
};
var noRetryOption = new Option<bool>("--no-retry") { Description = "Do not run failed tests a second time: one failure makes the run red (\"retry\": false in .flock.json)" };
var test = new Command("test", "Run this repository's tests on the fleet, the SSH hosts or this machine")
{
    planOption, frameworkOption, jsonOption, hostOption, busyOption, fleetOption, sshOption, localOption, noRetryOption, agentWaitOption,
};
test.Validators.Add(r =>
{
    if (new[] { r.GetValue(fleetOption), r.GetValue(sshOption), r.GetValue(localOption) }.Count(x => x) > 1)
        r.AddError("--fleet, --ssh and --local exclude each other");
    else if (r.GetValue(fleetFileOption) is not null && (r.GetValue(sshOption) || r.GetValue(localOption)))
        r.AddError("--fleet-file means --fleet; it does not go with --ssh or --local");
});
test.SetAction((parse, ct) =>
{
    var hostNames = HostNames(parse.GetValue(hostOption));
    var options = new TestRunOptions(
        parse.GetValue(planOption),
        parse.GetValue(jsonOption),
        hostNames,
        parse.GetValue(busyOption),
        parse.GetValue(hostsOption),
        Mode: parse.GetValue(fleetOption) || parse.GetValue(fleetFileOption) is not null ? RunMode.Fleet
            : parse.GetValue(sshOption) ? RunMode.Ssh
            : parse.GetValue(localOption) ? RunMode.Local
            : RunMode.Auto,
        FleetFile: parse.GetValue(fleetFileOption),
        AgentWaitSeconds: parse.GetValue(agentWaitOption),
        Frameworks: parse.GetValue(frameworkOption),
        NoRetry: parse.GetValue(noRetryOption));
    return TestCommand.RunAsync(options, Console.Out, Console.Error, ct);
});

var portOption = new Option<int>("--port") { Description = "Port to listen on", DefaultValueFactory = _ => UiCommand.DefaultPort };
var lanOption = new Option<bool>("--lan") { Description = "Listen on all interfaces (0.0.0.0) instead of 127.0.0.1" };
var ui = new Command("ui", "Serve a web page with the runs as they happen, earlier runs and the fleet") { portOption, lanOption };
portOption.Validators.Add(r =>
{
    if (r.Tokens.Count == 1 && int.TryParse(r.Tokens[0].Value, out var p) && p is < 0 or > 65535)
        r.AddError($"--port {p} is not a port");
});
ui.SetAction((parse, ct) =>
    UiCommand.RunAsync(new UiOptions(parse.GetValue(portOption), parse.GetValue(lanOption))
        { Fleet = new OrleansFleetSource(parse.GetValue(fleetFileOption)), FleetFile = parse.GetValue(fleetFileOption) }, Console.Out, Console.Error, ct));

List<string>? HostNames(string? value) =>
    value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

var envHostOption = new Option<string?>("--host") { Description = "Only these machines (comma-separated names)" };
var envRepoOption = new Option<string?>("--repo") { Description = "Only this repo's environments (the plan's repoName; default: every repo)" };
var purgeOption = new Option<bool>("--purge") { Description = "Also remove the environment's persistent containers and their volumes" };
var envStatus = new Command("status", "Show each machine's warm environments: repo, envKey, AppHost alive and ready, uptime, dashboard") { envHostOption, envRepoOption };
envStatus.SetAction((parse, ct) =>
    EnvCommand.StatusAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(envHostOption)), Console.Out, Console.Error, ct,
        repo: parse.GetValue(envRepoOption)));
var envDown = new Command("down", "Stop the warm environments' AppHosts") { envHostOption, envRepoOption, purgeOption };
envDown.SetAction((parse, ct) =>
    EnvCommand.DownAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(envHostOption)), parse.GetValue(purgeOption),
        Console.Out, Console.Error, ct, repo: parse.GetValue(envRepoOption)));
var env = new Command("env", "Show or stop the warm test environments that flock keeps on each machine (docs/warm-env.md)") { envStatus, envDown };

var setupHostOption = new Option<string?>("--host") { Description = "Only these machines (comma-separated names)" };
var setupPlanOption = new Option<string?>("--plan") { Description = "Shard plan whose test projects' runtimes to install (default: the repository's test projects, as flock test finds them)" };
var hostsSetup = new Command("setup",
    "Install the .NET SDK and runtimes the tests need on the hosts, without root, and print what needs root. Safe to run again") { setupHostOption, setupPlanOption };
hostsSetup.SetAction((parse, ct) =>
    HostSetup.RunAsync(parse.GetValue(hostsOption), HostNames(parse.GetValue(setupHostOption)), parse.GetValue(setupPlanOption),
        Console.Out, Console.Error, ct));
var hostsCommand = new Command("hosts", "Set up the SSH hosts of hosts.json (docs/ssh-hosts.md)") { hostsSetup };

var agentNameOption = new Option<string?>("--name") { Description = "Machine name (default: fleet.json name, else the certificate's name)" };
var agentSlotsOption = new Option<int?>("--slots") { Description = "Shards this machine runs at once (default: fleet.json slots)" };
var agentAdvertiseOption = new Option<string?>("--advertise") { Description = "Address other machines reach this one at" };
var agentSiloPortOption = new Option<int?>("--silo-port") { Description = $"Port for the other agents (default {Flock.Fleet.FleetConfig.DefaultSiloPort})" };
var agentGatewayPortOption = new Option<int?>("--gateway-port") { Description = $"Port for flock test, flock ui and flock fleet (default {Flock.Fleet.FleetConfig.DefaultGatewayPort})" };
var agent = new Command("agent", "Run this machine's fleet agent in the foreground (add-machine and fleet install-agent start it as a service)")
{
    agentNameOption, agentSlotsOption, agentAdvertiseOption, agentSiloPortOption, agentGatewayPortOption,
};
agent.SetAction((parse, ct) => Flock.Fleet.AgentCommand.RunAsync(new Flock.Fleet.AgentCliOptions(
    parse.GetValue(fleetFileOption), parse.GetValue(agentNameOption), parse.GetValue(agentSlotsOption), parse.GetValue(agentAdvertiseOption),
    parse.GetValue(agentSiloPortOption), parse.GetValue(agentGatewayPortOption)), Console.Error, ct));

var caDirOption = new Option<string?>("--dir") { Description = $"CA directory (default: {CommandLineText.Short(Flock.Fleet.FleetCommand.DefaultCaDir)})" };
var clusterIdOption = new Option<string?>("--cluster-id") { Description = "Fleet name, recorded in the CA (default: this machine's fleet.json, else home)" };
var initAdvertiseOption = new Option<string?>("--advertise") { Description = "This machine's LAN address: also give it a certificate and fleet.json (default with --store-ssh: its address toward the store)" };
var initNameOption = new Option<string?>("--name") { Description = "This machine's name in the fleet (default: its host name)" };
var initStoreSshOption = new Option<string?>("--store-ssh") { Description = "The always-on machine for Redis (user@host): start it there in Docker over SSH" };
var initStoreHostOption = new Option<string?>("--store-host") { Description = "The store's address as the fleet reaches it (default: the --store-ssh host)" };
var initStorePortOption = new Option<int>("--store-port") { DefaultValueFactory = _ => 6390 };
var fleetInit = new Command("init",
    "Create the fleet's certificate authority; with --store-ssh also this machine's certificate and fleet.json, and Redis on " +
    "the always-on machine. Safe to run again (add-machine --store does all of it)")
{
    caDirOption, clusterIdOption, initAdvertiseOption, initNameOption, initStoreSshOption, initStoreHostOption, initStorePortOption,
};
fleetInit.SetAction((parse, ct) =>
    parse.GetValue(initAdvertiseOption) is null && parse.GetValue(initStoreSshOption) is null
        ? Task.FromResult(Flock.Fleet.FleetCommand.Init(parse.GetValue(caDirOption), parse.GetValue(clusterIdOption) ?? Flock.Fleet.Bootstrap.DefaultClusterId, Console.Out, Console.Error))
        : Flock.Fleet.Bootstrap.RunAsync(new Flock.Fleet.InitOptions(parse.GetValue(caDirOption), parse.GetValue(clusterIdOption),
            parse.GetValue(initAdvertiseOption), parse.GetValue(initNameOption), parse.GetValue(initStoreSshOption),
            parse.GetValue(initStoreHostOption), parse.GetValue(initStorePortOption), parse.GetValue(fleetFileOption)), Console.Out, Console.Error, ct));
var certNameArg = new Argument<string>("name") { Description = "Machine (or client, or redis) the certificate is for" };
var certOutOption = new Option<string?>("--out") { Description = "Output directory (default: ./<name>)" };
var certSanOption = new Option<string[]>("--san") { Description = "Extra DNS name or IP address (repeatable)", AllowMultipleArgumentsPerToken = true };
var fleetCert = new Command("cert", "Issue a machine certificate signed by the fleet CA") { certNameArg, caDirOption, certOutOption, certSanOption };
fleetCert.SetAction(parse => Flock.Fleet.FleetCommand.Cert(parse.GetValue(certNameArg)!, parse.GetValue(caDirOption), parse.GetValue(certOutOption),
    parse.GetValue(certSanOption) ?? [], Console.Out, Console.Error));
var fleetStatus = new Command("status", "Show the machines (load, slots, warm environments) and the runs in progress");
fleetStatus.SetAction((parse, ct) => Flock.Fleet.FleetCommand.StatusAsync(parse.GetValue(fleetFileOption), Console.Out, Console.Error, ct));
var drainMachineArg = new Argument<string>("machine");
var drainOffOption = new Option<bool>("--off") { Description = "Take shards again" };
var fleetDrain = new Command("drain", "Let a machine finish its shards and take no new ones") { drainMachineArg, drainOffOption };
fleetDrain.SetAction((parse, ct) => Flock.Fleet.FleetCommand.DrainAsync(parse.GetValue(fleetFileOption), parse.GetValue(drainMachineArg)!,
    parse.GetValue(drainOffOption), Console.Out, Console.Error, ct));
var installStartOption = new Option<bool>("--start") { Description = "Also enable and start it (systemctl --user enable --now)" };
var installPrintOption = new Option<bool>("--print") { Description = "Only print the unit" };
var installSlotsOption = new Option<int?>("--slots") { Description = "Shards this machine runs at once; written to fleet.json (default: what it says, else one per 2 CPUs and 2.5 GiB, at most 4)" };
var installTransientOption = new Option<bool?>("--transient") { Description = "This machine comes and goes (a laptop): never preferred for run coordinators; written to fleet.json" };
var fleetInstallAgent = new Command("install-agent",
    "Run this machine's agent as a systemd user unit; no root needed") { installStartOption, installPrintOption, installSlotsOption, installTransientOption };
fleetInstallAgent.SetAction((parse, ct) => Flock.Fleet.FleetCommand.InstallAgentAsync(parse.GetValue(fleetFileOption),
    parse.GetValue(installStartOption), parse.GetValue(installPrintOption), Console.Out, Console.Error, ct,
    parse.GetValue(installSlotsOption), parse.GetValue(installTransientOption)));
var addNameArg = new Argument<string>("name") { Description = "The machine's name in the fleet" };
var addSshOption = new Option<string>("--ssh") { Description = "user@host or ssh://user@host:port (keys must work without prompts)", Required = true };
var addSanOption = new Option<string[]>("--san") { Description = "Extra DNS name or IP for its certificate (repeatable)", AllowMultipleArgumentsPerToken = true };
var addAdvertiseOption = new Option<string?>("--advertise") { Description = "Its LAN address, where other machines reach it (default: what its fleet.json says, else the first --san IP, else the address its SSH host stands for from here)" };
var addSlotsOption = new Option<int?>("--slots") { Description = "Shards it runs at once (default: what its fleet.json says, else one per 2 CPUs and 2.5 GiB, at most 4)" };
var addSiloPortOption = new Option<int?>("--silo-port") { Description = $"Default: what its fleet.json says, else {Flock.Fleet.FleetConfig.DefaultSiloPort}" };
var addGatewayPortOption = new Option<int?>("--gateway-port") { Description = $"Default: what its fleet.json says, else {Flock.Fleet.FleetConfig.DefaultGatewayPort}" };
var addTransientOption = new Option<bool?>("--transient") { Description = "It comes and goes (an evening desktop): never preferred for run coordinators (--transient false to undo; default: what its fleet.json says)" };
var addRedisOption = new Option<string?>("--redis") { Description = "The store as that machine reaches it (default: this machine's fleet.json)" };
var addPlanOption = new Option<string?>("--plan") { Description = "Also install the .NET SDK and runtimes this plan's repository needs (as flock hosts setup --plan does)" };
var addRepoOption = new Option<string?>("--repo") { Description = "Also install the .NET SDK and runtimes this repository's tests need (its test projects and global.json); remembered for flock fleet update" };
var addStoreOption = new Option<bool>("--store") { Description = "This machine also keeps the fleet's store (Redis); without a fleet here yet, sets it up first (as flock fleet init --store-ssh)" };
var addJoinWaitOption = new Option<int>("--join-wait") { Description = "Seconds to wait for it to join", DefaultValueFactory = _ => 90 };
var fleetAddMachine = new Command("add-machine",
    "Add a machine you reach over SSH: installs flock's agent and .NET there without root, prints what needs root, and checks " +
    "that it joined. Safe to run again")
{
    addNameArg, addSshOption, addSanOption, addAdvertiseOption, addSlotsOption, addSiloPortOption, addGatewayPortOption,
    addTransientOption, addRedisOption, caDirOption, addJoinWaitOption, addPlanOption, addRepoOption, addStoreOption, initStorePortOption,
};
fleetAddMachine.SetAction((parse, ct) => Flock.Fleet.AddMachine.RunAsync(new Flock.Fleet.AddMachineOptions(
    parse.GetValue(addNameArg)!, parse.GetValue(addSshOption)!, parse.GetValue(addSanOption) ?? [], parse.GetValue(addAdvertiseOption),
    parse.GetValue(addSlotsOption), parse.GetValue(addSiloPortOption), parse.GetValue(addGatewayPortOption), parse.GetValue(addTransientOption),
    parse.GetValue(addRedisOption), parse.GetValue(caDirOption), parse.GetValue(fleetFileOption), parse.GetValue(addJoinWaitOption),
    parse.GetValue(addPlanOption), parse.GetValue(addRepoOption), parse.GetValue(addStoreOption), parse.GetValue(initStorePortOption)),
    Console.Out, Console.Error, ct));
var updateNamesArg = new Argument<string[]>("machines") { Description = "Only these machines (default: every machine add-machine set up from here)", Arity = ArgumentArity.ZeroOrMore };
var updateForceOption = new Option<bool>("--force") { Description = "Also set up machines that are online on this build already (restarts their agents)" };
var fleetUpdate = new Command("update",
    "Bring the machines set up from here to this flock build. flock test does it by itself for agents that are online")
{
    updateNamesArg, caDirOption, addJoinWaitOption, updateForceOption,
};
fleetUpdate.SetAction((parse, ct) => Flock.Fleet.FleetUpdate.CommandAsync(parse.GetValue(fleetFileOption), parse.GetValue(updateNamesArg) ?? [],
    parse.GetValue(caDirOption), parse.GetValue(addJoinWaitOption), Console.Out, Console.Error, ct, parse.GetValue(updateForceOption)));
var removeNameArg = new Argument<string>("machine");
var fleetRemove = new Command("remove-machine", "Take a machine out of the fleet: stops its agent, deletes its certificate and fleet.json") { removeNameArg };
fleetRemove.SetAction((parse, ct) => Flock.Fleet.FleetUpdate.RemoveAsync(parse.GetValue(fleetFileOption), parse.GetValue(removeNameArg)!, Console.Out, Console.Error, ct));
var doctorNamesArg = new Argument<string[]>("machines") { Description = "Only these machines (default: every machine in machines.json)", Arity = ArgumentArity.ZeroOrMore };
var fleetDoctor = new Command("doctor",
    "Check every machine set up from here, for the repository here, and print how to fix what it finds")
{
    doctorNamesArg,
};
fleetDoctor.SetAction((parse, ct) => Flock.Fleet.FleetDoctor.RunAsync(parse.GetValue(fleetFileOption), parse.GetValue(doctorNamesArg) ?? [], Console.Out, Console.Error, ct));
var trafficSecondsOption = new Option<int>("--seconds") { Description = "How long to measure", DefaultValueFactory = _ => 30 };
var fleetTraffic = new Command("traffic", "Show what each machine's agent sends and receives") { trafficSecondsOption };
fleetTraffic.SetAction((parse, ct) => Flock.Fleet.FleetCommand.TrafficAsync(parse.GetValue(fleetFileOption), Math.Max(1, parse.GetValue(trafficSecondsOption)),
    Console.Out, Console.Error, ct));
var wakeNamesArg = new Argument<string[]>("machines") { Arity = ArgumentArity.ZeroOrMore, Description = "Default: every registered machine with a MAC address" };
var wakePortOption = new Option<int>("--port") { Description = "UDP port of the magic packet", DefaultValueFactory = _ => Flock.Fleet.WakeOnLan.DefaultPort };
var fleetWake = new Command("wake", "Wake sleeping machines with Wake-on-LAN (\"wakeOnRun\": true in fleet.json does it when a run starts)")
{
    wakeNamesArg, wakePortOption,
};
fleetWake.SetAction((parse, ct) => Flock.Fleet.WakeOnLan.CommandAsync(parse.GetValue(fleetFileOption), parse.GetValue(wakeNamesArg) ?? [],
    parse.GetValue(wakePortOption), Console.Out, Console.Error, ct));
var fleetCommand = new Command("fleet", "Set up and manage the fleet (docs/fleet.md)")
{
    fleetInit, fleetCert, fleetStatus, fleetDrain, fleetInstallAgent, fleetAddMachine, fleetUpdate, fleetRemove, fleetDoctor, fleetTraffic, fleetWake,
};

var planOutOption = new Option<string?>("--out") { Description = "Write the plan to this file instead of printing it" };
var planCommand = new Command("plan", "Print how flock test would split the tests here, without running them") { planOutOption };
planCommand.SetAction((parse, ct) => PlanCommand.RunAsync(parse.GetValue(planOutOption), parse.GetValue(hostsOption), parse.GetValue(fleetFileOption), Console.Out, Console.Error, ct));

var shellArg = new Argument<string>("shell") { Description = "bash, zsh or fish" };
shellArg.AcceptOnlyFromAmong("bash", "zsh", "fish");
var completion = new Command("completion", "Print the line that completes flock's commands and options in your shell; the comment at its end says how to install it") { shellArg };
completion.SetAction(parse => Console.Out.WriteLine(CommandLineText.Completion(parse.GetValue(shellArg)!, 
    Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self) != "dotnet" ? self : "flock")));

var root = new RootCommand("Run a .NET repository's tests on all your machines. Documentation: https://github.com/Sossenbinder/Flock")
{
    test, planCommand, ui, fleetCommand, hostsCommand, doctor, env, agent, completion, hostsOption, fleetFileOption,
};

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

var parsed = root.Parse(args);
if (!args.Any(a => a is "--help" or "-h" or "-?" or "--version")
    && Platform.Refuses(Platform.Current, Platform.CommandPath(parsed.CommandResult), parsed.GetValue(fleetOption) || parsed.GetValue(fleetFileOption) is not null) is { } refusal)
{
    Console.Error.WriteLine($"flock: {refusal}");
    return ExitCodes.Usage;
}
if (parsed.Action is System.CommandLine.Invocation.ParseErrorAction)
{
    var text = CommandLineText.Usage(parsed);
    if (text is not null)
    {
        Console.Error.WriteLine(text);
        return ExitCodes.Usage;
    }
    await root.Parse([.. Platform.CommandPath(parsed.CommandResult), "--help"]).InvokeAsync();
    return ExitCodes.Usage;
}
try
{
    var code = await parsed.InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null, EnableDefaultExceptionHandler = false }, cts.Token);
    return code;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    return ExitCodes.Cancelled;
}
catch (Exception ex) when (ex is Flock.Fleet.FleetConfigException or Flock.Fleet.FleetCertException or HostsConfigException or PlanException or GitException)
{
    Console.Error.WriteLine($"flock: {ex.Message}");
    return ExitCodes.Usage;
}
catch (System.ComponentModel.Win32Exception ex) when (ex.Message.Contains("file path 'git'", StringComparison.Ordinal) || ex.Message.Contains("file path 'bash'", StringComparison.Ordinal))
{
    Console.Error.WriteLine("flock: git and bash have to be installed here; one of them is not on the PATH");
    return ExitCodes.Usage;
}
catch (Exception ex) when (ex is Orleans.Runtime.OrleansException or TimeoutException)
{
    // A machine that has just gone or come back: a minute later the others know.
    Console.Error.WriteLine($"flock: the fleet did not answer: {Flock.Fleet.AgentCommand.FirstLine(ex)}; try again in a minute, or ask `flock fleet doctor`");
    return ExitCodes.Failed;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"flock: unexpected error, please report it:\n{ex}");
    return ExitCodes.Failed;
}
