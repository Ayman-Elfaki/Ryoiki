using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki;

// Announces a service registration and an endpoint to any host, exactly as a third-party generator would.
[assembly: ModuleContribution(typeof(Shop.Auditing.AuditingContribution))]

namespace Shop.Auditing;

/// <summary>
/// Records what was asked of a feature and how it ended, and what that caused in the background. Reading changes nothing and is not
/// recorded.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
[Behavior(typeof(AuditBehavior<,>))]
public sealed class AuditedAttribute : Attribute;

/// <summary>Whoever is signed in, for a plugin that does not know what the shop calls its users.</summary>
[Id]
public readonly partial record struct ActorId;

public sealed record AuditEntry(string Feature, string Message, bool Succeeded, ActorId? By);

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

/// <summary>Around features as well as event handlers, jobs and workflows.</summary>
public sealed class AuditBehavior<TMessage, TOutcome>(AuditLog log, IWorkContext context) : IBehavior<TMessage, TOutcome>
    where TOutcome : IOutcome
{
    public async Task<TOutcome> Handle(TMessage message, Next<TOutcome> next, CancellationToken cancellationToken)
    {
        var outcome = await next();
        var actor = context.CausedBy<ActorId>();
        var name = outcome is Delivery
            // What nobody caused, such as the regular orders of new stock, would only fill the log.
            ? actor is null ? null : context.Work?.Name
            // A message is nested in its feature, and is called Query if the feature only reads.
            : typeof(TMessage) is { Name: not "Query", DeclaringType.Name: var feature } ? feature : null;
        if (name is not null)
        {
            log.Add(new AuditEntry(name, message?.ToString() ?? "", outcome.Succeeded, actor));
        }

        return outcome;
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
