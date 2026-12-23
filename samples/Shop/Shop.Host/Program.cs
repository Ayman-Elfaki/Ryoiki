using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ryoiki;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;

[assembly: RyoikiHost]

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("shop")
    ?? "Host=localhost;Username=postgres;Password=postgres;Database=shop";

builder.Services.AddRyoiki(ryoiki => ryoiki.UseDatabase((options, schema) =>
    options.UseNpgsql(connection, npgsql => npgsql
        .MigrationsAssembly("Shop.Host")
        .MigrationsHistoryTable("migrations", schema))));
builder.Services.AddHealthChecks().AddRyoiki();
builder.Services.AddOpenApi(options => options.AddRyoiki());
builder.Services.AddAuthentication("Demo").AddScheme<AuthenticationSchemeOptions, DemoAuthentication>("Demo", null);

var app = builder.Build();
app.UseAuthentication();
app.MapOpenApi();
app.MapHealthChecks("/health");
app.MapRyoiki();
app.Run();

/// <summary>For the sample only: trusts an <c>X-User</c> header. Use a real scheme in a real application.</summary>
internal sealed class DemoAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Guid.TryParse(Request.Headers["X-User"], out var user)
            ? AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user.ToString())], Scheme.Name)), Scheme.Name))
            : AuthenticateResult.NoResult());
}

public partial class Program;
