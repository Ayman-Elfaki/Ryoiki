using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry.Trace;
using Ryoiki;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;
using Shop.Catalog.Features;
using Shop.Host;
using Shop.Host.Demo;
using Shop.ServiceDefaults;

[assembly: RyoikiHost]

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("shop")
    ?? "Host=localhost;Username=postgres;Password=postgres;Database=shop";

builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Telemetry.Name, "Npgsql").SetSampler(new ParentBasedSampler(new WithoutPolling())))
    .WithMetrics(metrics => metrics.AddMeter(Telemetry.Name));

builder.Services.AddRyoiki(ryoiki => ryoiki
    .UseDatabase((options, schema) => options.UseNpgsql(connection, npgsql => npgsql
        .MigrationsAssembly("Shop.Host")
        .MigrationsHistoryTable("migrations", schema)))
    .ConfigureWorkers(workers =>
    {
        workers.KeepDone = TimeSpan.FromDays(7);
        workers.MaxAttempts = builder.Configuration.GetValue("Workers:MaxAttempts", workers.MaxAttempts);

        // Those of one order stay in their order, because its events have a Key.
        workers.Events(events => events.Parallelism = 4);

        // What the mail server accepts, however many hosts there are.
        workers.Queue("mail", mail => mail.Limit = new(100, TimeSpan.FromMinutes(1)));
    }));

// Whatever is registered after AddRyoiki replaces its default.
builder.Services.Replace(ServiceDescriptor.Singleton<IErrorMapper, TracedErrorMapper>());
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDemo();
}

builder.Services.AddHealthChecks().AddRyoiki();
builder.Services.AddOpenApi(options => options.AddRyoiki());
builder.Services.AddOpenApi("staff", options => options.AddRyoiki());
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
