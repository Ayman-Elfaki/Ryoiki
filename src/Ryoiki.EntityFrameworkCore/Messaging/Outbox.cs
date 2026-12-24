using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Hands committed events to the transport.</summary>
public sealed class OutboxDispatcher<TDb>(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    WorkerOptions options,
    IEventTransport transport,
    ILogger<OutboxDispatcher<TDb>> logger) : LeasedQueue<TDb, OutboxRow>(scopes, clock, options, logger)
    where TDb : ModuleDbContext
{
    protected override Task<Delivery> Run(OutboxRow row, CancellationToken cancellationToken) =>
        transport.Publish(new EventEnvelope(row.Id, row.Name, row.EventVersion, row.Payload, row.CreatedAt), cancellationToken);

    protected override async Task<int> DeleteDone(TDb db, DateTimeOffset before, int max, CancellationToken cancellationToken) =>
        Math.Max(
            await base.DeleteDone(db, before, max, cancellationToken),
            await db.Set<InboxRow>().Where(row => row.HandledAt < before)
                .OrderBy(row => row.HandledAt).Take(max).ExecuteDeleteAsync(cancellationToken));

    private protected override async Task Clear(TDb db, CancellationToken cancellationToken)
    {
        await base.Clear(db, cancellationToken);
        await db.Set<InboxRow>().ExecuteDeleteAsync(cancellationToken);
    }
}

/// <summary>Runs every subscribed handler in this process, each in its own scope.</summary>
public sealed class InProcessTransport(
    IEnumerable<EventSubscription> subscriptions, IServiceScopeFactory scopes, ILogger<InProcessTransport> logger)
    : IEventTransport
{
    private readonly ILookup<(string, int), EventSubscription> _subscriptions =
        subscriptions.ToLookup(subscription => (subscription.EventName, subscription.EventVersion));

    /// <summary>Handlers that were still running when the time for their event was over.</summary>
    private readonly ConcurrentDictionary<EventSubscription, bool> _slow = new();

    private readonly HashSet<string> _names = [.. subscriptions.Select(subscription => subscription.EventName)];

    public async Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        // An event that nobody subscribes to is normal. One whose handlers moved on to another version would be lost.
        if (!_subscriptions.Contains((envelope.Name, envelope.Version)) && _names.Contains(envelope.Name))
        {
            logger.LogWarning("Only other versions of {Event} than {Version} have handlers.", envelope.Name, envelope.Version);
            return new Delivery.Retry($"Nothing handles {envelope.Name} in version {envelope.Version}, only in others.");
        }

        // One failing handler does not hold back the others: they finish now and are skipped when the event is retried. One
        // that takes all the time goes last from then on.
        Delivery outcome = new Delivery.Done();
        foreach (var subscription in _subscriptions[(envelope.Name, envelope.Version)].OrderBy(_slow.ContainsKey))
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcome = await Deliver(subscription, envelope, cancellationToken) switch
            {
                Delivery.Done => outcome,
                Delivery.Retry retry => new Delivery.Retry($"{subscription.Handler}: {retry.Reason}"),
                Delivery.Dead dead => outcome is Delivery.Retry
                    ? outcome
                    : new Delivery.Dead($"{subscription.Handler}: {dead.Reason}"),
            };
        }

        return outcome;
    }

    private async Task<Delivery> Deliver(
        EventSubscription subscription, EventEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await subscription.Deliver(scope.ServiceProvider, envelope, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Handler} failed on {Event} {Id}.", subscription.Handler, envelope.Name, envelope.Id);
            return new Delivery.Retry($"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _slow.TryAdd(subscription, true);
            }
        }
    }
}

/// <summary>Runs handlers and jobs inside a module's unit of work. Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Inbox
{
    /// <summary>Runs the handler unless it already processed this event, and commits its changes with the proof.</summary>
    public static async Task<Delivery> Once(
        ModuleDbContext db,
        EventEnvelope envelope,
        string handler,
        TimeProvider clock,
        Func<Task<Delivery>> handle,
        CancellationToken cancellationToken)
    {
        if (await db.Set<InboxRow>().AnyAsync(row => row.EventId == envelope.Id && row.Handler == handler, cancellationToken))
        {
            return new Delivery.Done();
        }

        var delivery = await handle();
        if (delivery is not Delivery.Done)
        {
            db.Discard();
            return delivery;
        }

        db.Set<InboxRow>().Add(new InboxRow { EventId = envelope.Id, Handler = handler, HandledAt = clock.GetUtcNow() });
        return Delivery.From(await ((IUnitOfWork)db).Commit(cancellationToken));
    }
}
