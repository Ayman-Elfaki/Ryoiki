using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Shop.Host.Demo;

/// <summary>
/// Real time, moved ahead on request, so that nobody has to wait three days for an order to expire. Timers are not
/// affected. A restart of the host returns to the present.
/// </summary>
public sealed class DemoClock : TimeProvider
{
    private long _ahead;

    public TimeSpan Ahead => new(Interlocked.Read(ref _ahead));

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ahead, by.Ticks);
}

public sealed record DeliveredEvent(DateTimeOffset At, string Name, int Version, string Payload, string Outcome, string? Reason);

/// <summary>The latest deliveries, for the operations page.</summary>
public sealed class EventFeed
{
    private const int Capacity = 100;

    private readonly ConcurrentQueue<DeliveredEvent> _events = new();

    public IEnumerable<DeliveredEvent> Latest => _events.Reverse();

    public void Add(DeliveredEvent delivered)
    {
        _events.Enqueue(delivered);
        while (_events.Count > Capacity && _events.TryDequeue(out _))
        {
        }
    }
}

/// <summary>Delivers events the usual way and takes notes. One that sends them to a broker would take the same place.</summary>
internal sealed class RecordingTransport(InProcessTransport inner, EventFeed feed, TimeProvider clock) : IEventTransport
{
    public async Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken) =>
        Record(envelope, await inner.Publish(envelope, cancellationToken));

    public async Task<Delivery> GiveUp(EventEnvelope envelope, Delivery.Dead reason, CancellationToken cancellationToken) =>
        Record(envelope, await inner.GiveUp(envelope, reason, cancellationToken));

    private Delivery Record(EventEnvelope envelope, Delivery delivery)
    {
        var (outcome, reason) = delivery switch
        {
            Delivery.Done done => (done.Skipped is null ? "done" : "skipped", done.Skipped),
            Delivery.Retry retry => ("retry", retry.Reason),
            Delivery.Dead dead => ("dead", dead.Reason),
        };
        var payload = envelope.HasSecret ? "Has a [Secret]" : envelope.Payload;
        feed.Add(new DeliveredEvent(clock.GetUtcNow(), envelope.Name, envelope.Version, payload, outcome, reason));
        return delivery;
    }
}

internal static class DemoServices
{
    public static void AddDemo(this IServiceCollection services)
    {
        services.AddSingleton<DemoClock>();
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(provider => provider.GetRequiredService<DemoClock>()));
        services.AddSingleton<EventFeed>();
        services.AddSingleton<InProcessTransport>();
        services.Replace(ServiceDescriptor.Singleton<IEventTransport, RecordingTransport>());
    }
}
