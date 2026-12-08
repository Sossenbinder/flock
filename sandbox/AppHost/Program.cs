// flock sandbox: two SSH "machines" and a client on one private container network, so flock's SSH path
// (probe, git push over ssh, worktree locks, remote jobs, scp of TRX files, kill) runs for real on one laptop.
// Nothing here touches your own ~/.ssh or real hosts. See sandbox/README.md.

var builder = DistributedApplication.CreateBuilder(args);

var sandbox = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, ".."));
var node = Path.Combine(sandbox, "node");
var flockBuild = Path.Combine(sandbox, ".out", "flock");
if (!File.Exists(Path.Combine(flockBuild, "Flock.dll")))
    throw new InvalidOperationException($"No flock build at {flockBuild}. Run: dotnet publish src/Flock -c Release -o sandbox/.out/flock");

IResourceBuilder<ContainerResource> Host(string name) =>
    builder.AddDockerfile(name, node)
        .WithEnvironment("FLOCK_SANDBOX_ROLE", "host")
        .WithEnvironment("FLOCK_SANDBOX_NAME", name)
        .WithVolume("flock-sandbox-keys", "/keys", isReadOnly: true)
        .WithVolume("flock-sandbox-shared", "/shared");

var hostA = Host("host-a");
var hostB = Host("host-b");

builder.AddDockerfile("client", node)
    .WithEnvironment("FLOCK_SANDBOX_ROLE", "client")
    .WithEnvironment("FLOCK_SANDBOX_HOSTS", "host-a host-b")
    .WithVolume("flock-sandbox-keys", "/keys")
    .WithVolume("flock-sandbox-shared", "/shared")
    .WithBindMount(flockBuild, "/opt/flock", isReadOnly: true)
    .WithBindMount(Path.Combine(sandbox, "sample"), "/src/sample", isReadOnly: true)
    .WithBindMount(Path.Combine(sandbox, "hosts.json"), "/src/hosts.json", isReadOnly: true)
    .WithHttpEndpoint(port: 5190, targetPort: 5180, name: "flock-ui")
    .WithReferenceRelationship(hostA)
    .WithReferenceRelationship(hostB);

builder.Build().Run();
