using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki;

// Announces a service registration to any host, exactly as a third-party generator would.
[assembly: ModuleContribution(typeof(Shop.Auditing.AuditingContribution))]

namespace Shop.Auditing;

/// <summary>Records who used a feature and how it ended.</summary>
[AttributeUsage(AttributeTargets.Class)]
[Behavior(typeof(AuditBehavior<,>))]
public sealed class AuditedAttribute : Attribute;

public sealed record AuditEntry(string Message, bool Succeeded);

public sealed class AuditLog
{
    private readonly ConcurrentQueue<AuditEntry> _entries = new();

    public IReadOnlyCollection<AuditEntry> Entries => _entries;

    public void Add(AuditEntry entry) => _entries.Enqueue(entry);
}

public sealed class AuditBehavior<TMessage, TResponse>(AuditLog log) : IBehavior<TMessage, TResponse>
    where TResponse : notnull
{
    public async Task<Result<TResponse>> Handle(TMessage message, Next<TResponse> next, CancellationToken cancellationToken)
    {
        var result = await next();
        log.Add(new AuditEntry(message?.ToString() ?? "", result.Succeeded));
        return result;
    }
}

public static class AuditingContribution
{
    public static void ConfigureServices(IServiceCollection services) => services.AddSingleton<AuditLog>();
}
