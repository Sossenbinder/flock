// flock fleet sandbox: the membership store, three agents with different CPU and memory limits, and a client, on one
// machine (sandbox/fleet/README.md, docs/fleet.md).
//
// Every node is a container on the host network with the host's Docker socket, started by sandbox/fleet/fleet.sh.
// The nodes are executables wrapping `docker run` rather than Aspire container resources because Aspire 13.6.5 did
// not start a container given `--network host` (docs/fleet-design.md, decision 15), and host networking is what lets the
// containers that Testcontainers and the warm Aspire environment start from inside an agent be reached at localhost.
// agent-3 starts only when asked (dashboard, or `fleet.sh start agent-3`): the "joins mid-run" scenario.

var builder = DistributedApplication.CreateBuilder(args);

var fleet = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, ".."));
var script = Path.Combine(fleet, "fleet.sh");
if (!File.Exists(Path.Combine(fleet, ".state", "ca", "ca.crt")))
    throw new InvalidOperationException($"The sandbox is not set up. Run: {script} setup");

IResourceBuilder<ExecutableResource> Node(string name) =>
    builder.AddExecutable(name, script, fleet, "run", name);

var redis = Node("redis");
var agents = new[] { "agent-1", "agent-2", "agent-3" }
    .Select(name => Node(name).WaitFor(redis))
    .ToList();
agents[2].WithExplicitStart();

Node("client")
    .WaitFor(redis)
    .WithReferenceRelationship(agents[0])
    .WithReferenceRelationship(agents[1])
    .WithReferenceRelationship(agents[2]);

builder.Build().Run();
