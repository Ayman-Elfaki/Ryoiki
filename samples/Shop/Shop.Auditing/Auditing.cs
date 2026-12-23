using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki;

// Announces a service registration and an endpoint to any host, exactly as a third-party generator would.
[assembly: ModuleContribution(typeof(Shop.Auditing.AuditingContribution))]

namespace Shop.Auditing;

/// <summary>Records what was asked of a feature and how it ended. Reading changes nothing and is not recorded.</summary>
[AttributeUsage(AttributeTargets.Class)]
[Behavior(typeof(AuditBehavior<,>))]
public sealed class AuditedAttribute : Attribute;

public sealed record AuditEntry(string Feature, string Message, bool Succeeded);

/// <summary>Keeps the latest entries in memory. A real one would store them.</summary>
public sealed class AuditLog
{
    private const int Capacity = 200;

    private readonly ConcurrentQueue<AuditEntry> _entries = new();

    public IReadOnlyCollection<AuditEntry> Entries => _entries;

    public void Add(AuditEntry entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > Capacity && _entries.TryDequeue(out _))
        {
        }
    }
}

public sealed class AuditBehavior<TMessage, TResponse>(AuditLog log) : IBehavior<TMessage, TResponse>
    where TResponse : notnull
{
    public async Task<Result<TResponse>> Handle(TMessage message, Next<TResponse> next, CancellationToken cancellationToken)
    {
        var result = await next();

        // A message is nested in its feature, and is called Query if the feature only reads.
        if (typeof(TMessage) is { Name: not "Query", DeclaringType.Name: var feature })
        {
            log.Add(new AuditEntry(feature, message?.ToString() ?? "", result.Succeeded));
        }

        return result;
    }
}

public static class AuditingContribution
{
    public static void ConfigureServices(IServiceCollection services) => services.AddSingleton<AuditLog>();

    /// <summary>This is not a feature, so no <c>[Require]</c> protects it and it has to ask for itself.</summary>
    public static void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints
        .MapGet("/audit", (AuditLog log, ICurrentUser user) => user.HasClaim("role", "staff")
            ? Results.Ok(log.Entries.Reverse())
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "You are not allowed to do this."))
        .WithTags("auditing");
}
