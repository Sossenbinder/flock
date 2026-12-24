// The AppHost the tests start themselves through Aspire.Hosting.Testing (samples/aspire-testing/README.md, "Aspire.Hosting.Testing on
// the fleet"). Nothing here is persistent: every test class gets its own Postgres on a random port, and it goes away
// with the class. That is the opposite of samples/aspire-env, where flock keeps one environment warm per machine.
var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres");
postgres.AddDatabase("shop");

builder.Build().Run();
