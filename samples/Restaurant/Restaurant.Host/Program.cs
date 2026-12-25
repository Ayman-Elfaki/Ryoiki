using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Trace;
using Restaurant.Guests.Contracts;
using Restaurant.Host;
using Restaurant.Host.Demo;
using Restaurant.ServiceDefaults;
using Ryoiki;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;

[assembly: RyoikiHost]

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("restaurant")
    ?? "Host=localhost;Username=postgres;Password=postgres;Database=restaurant";

builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Telemetry.Name, "Npgsql").SetSampler(new ParentBasedSampler(new WithoutPolling())))
    .WithMetrics(metrics => metrics.AddMeter(Telemetry.Name));

builder.Services.AddRyoiki(ryoiki => ryoiki
    .UseDatabase((options, schema) => options.UseNpgsql(connection, npgsql => npgsql
        .MigrationsAssembly("Restaurant.Host")
        .MigrationsHistoryTable("migrations", schema)))
    .ConfigureWorkers(workers =>
    {
        workers.KeepDone = TimeSpan.FromDays(7);
        workers.MaxAttempts = builder.Configuration.GetValue("Workers:MaxAttempts", workers.MaxAttempts);

        // Those of one reservation stay in their order, because they have a Key.
        workers.Events(events => events.Parallelism = 4);
    }));

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDemo();
}

builder.Services.AddHealthChecks().AddRyoiki();
builder.Services.AddOpenApi(options => options.AddRyoiki());
builder.Services.AddAuthentication("Demo").AddScheme<AuthenticationSchemeOptions, DemoAuthentication>("Demo", null);

var app = builder.Build();
if (args is ["migrate"])
{
    await Database.Prepare(app.Services);
    return;
}

app.UseAuthentication();
app.MapOpenApi();
app.MapServiceDefaults();
app.MapRyoiki();
app.MapRyoikiOperations<Staff>("/ops");
if (app.Environment.IsDevelopment())
{
    app.MapDemo();
}

app.Run();

public partial class Program;
