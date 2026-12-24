using System.Text.Json;

namespace Ryoiki;

/// <summary>An event on its way to its handlers.</summary>
public sealed record EventEnvelope(Guid Id, string Name, int Version, string Payload, DateTimeOffset At)
{
    public T Read<T>() where T : IEvent =>
        JsonSerializer.Deserialize<T>(Payload, StoredJson.Options) ?? throw new JsonException($"Event {Name} has no payload.");
}

/// <summary>How a delivery ended.</summary>
public closed record Delivery
{
    /// <summary>Handled, or handled before.</summary>
    public sealed record Done : Delivery;

    /// <summary>Could not be handled yet. Tried again later, until attempts run out.</summary>
    public sealed record Retry(string Reason) : Delivery;

    /// <summary>Can never be handled. Kept for inspection.</summary>
    public sealed record Dead(string Reason) : Delivery;

    /// <summary>A failed handler is retried; the error may be transient.</summary>
    public static Delivery From(Result result) =>
        result.TryGetValue(out Error? error) ? new Retry($"{error.Code}: {error.Message}") : new Done();
}

/// <summary>One handler of one event. Registered by generated code.</summary>
public sealed record EventSubscription(
    string EventName,
    int EventVersion,
    string Handler,
    Func<IServiceProvider, EventEnvelope, CancellationToken, Task<Delivery>> Deliver);

/// <summary>Carries committed events to their handlers. The default runs them in this process.</summary>
public interface IEventTransport
{
    Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>Background work known to a module. Registered by generated code.</summary>
/// <param name="Queue">See <see cref="JobAttribute.Queue"/>.</param>
public sealed record JobDefinition(
    string Module,
    string Name,
    string? Cron,
    TimeSpan? Every,
    Func<IServiceProvider, string?, CancellationToken, Task<Delivery>> Run,
    string? Queue = null);

/// <summary>Queues background work in the current unit of work, so it is scheduled only if the commit succeeds.</summary>
public interface IJobScheduler
{
    void Enqueue(string job, object? args, DateTimeOffset due);
}
