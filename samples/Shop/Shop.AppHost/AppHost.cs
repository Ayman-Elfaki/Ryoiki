// Starts the whole sample: a database, its migrations, the shop and its user interface.
var builder = DistributedApplication.CreateBuilder(args);

const string host = "../Shop.Host/Shop.Host.csproj";

// Without a volume every run starts with the same fresh data, and the demo clock never lags behind it.
var database = builder.AddPostgres("postgres").WithImageTag("18.3").AddDatabase("shop");

// The same program as the shop. With this argument it creates the schemas, adds the first products and ends.
var migrations = builder.AddDotnetProject("migrations", host, options => options.ExcludeLaunchProfile = true)
    .WithArgs("migrate")
    .WithReference(database)
    .WaitFor(database);

var api = builder.AddDotnetProject("api", host)
    .WithReference(database)
    .WaitForCompletion(migrations)
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("web", "../Shop.Web/Shop.Web.csproj")
    .WithEnvironment("Shop__Api", api.GetEndpoint("http"))
    .WaitFor(api)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();
