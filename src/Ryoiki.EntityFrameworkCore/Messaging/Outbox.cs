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
    protected override Task<Delivery> Run(OutboxRow row, CancellationToken cancellationToken) => row.Secret is Secrets.Removed
        ? Task.FromResult(WithoutSecret())
        : transport.Publish(Envelope(row), cancellationToken);

    private protected override Task<Delivery> GiveUp(OutboxRow row, Delivery.Dead reason, CancellationToken cancellationToken) =>
        transport.GiveUp(Envelope(row), reason, cancellationToken);

    private EventEnvelope Envelope(OutboxRow row) => new(
        row.Id, row.Name, row.EventVersion, row.Whole!, row.CreatedAt, row.Attempts, IsLast: row.Attempts >= MaxAttempts)
    {
        Context = row.Context,
        HasSecret = row.Secret is not null,
    };

    /// <summary>All events of a module share it, because what happened to one thing can be told by several events. No job has this name.</summary>
    private const string AllEvents = "*events";

    private protected override string? LockScope(TDb db, OutboxRow row) => row.Key is null ? null : AllEvents;

    private protected override IQueryable<OutboxRow> InTurn(TDb db, IQueryable<OutboxRow> rows, DateTimeOffset now, bool alone)
    {
        var events = db.Set<OutboxRow>();
        return rows.Where(row => row.Key == null || !events.Any(other =>
            other.Key == row.Key && other.DoneAt == null && other.DeadAt == null
            && (other.Attempts > 0 || other.DueAt <= now)
            && (other.CreatedAt < row.CreatedAt || (other.CreatedAt == row.CreatedAt && other.Id.CompareTo(row.Id) < 0))
            && (alone || other.DueAt > now || other.LeaseUntil > now
                || other.DueAt > row.DueAt || (other.DueAt == row.DueAt && other.Id.CompareTo(row.Id) > 0))));
    }

    private protected override IQueryable<OutboxRow> Unlocked(TDb db, IQueryable<OutboxRow> rows, DateTimeOffset now)
    {
        var locks = db.Set<WorkLock>();
        return rows.Where(row => row.Key == null || !locks.Any(held => held.Scope == AllEvents && held.Key == row.Key && held.LeaseUntil > now));
    }

    protected override async Task<int> DeleteDone(TDb db, DateTimeOffset before, int max, CancellationToken cancellationToken) =>
        Math.Max(
            await base.DeleteDone(db, before, max, cancellationToken),
            await db.Set<InboxRow>().Where(row => row.HandledAt < before)
                .OrderBy(row => row.HandledAt).Take(max).ExecuteDeleteAsync(cancellationToken));

    private protected override async Task<int> DeleteExpired(TDb db, DateTimeOffset now, int max, CancellationToken cancellationToken)
    {
        // Left behind by workers that died. There are never many.
        await db.Set<WorkLock>().Where(row => row.LeaseUntil < now).ExecuteDeleteAsync(cancellationToken);
        var most = await db.Set<WorkKey>().Where(row => row.ExpiresAt < now).OrderBy(row => row.ExpiresAt).Take(max).ExecuteDeleteAsync(cancellationToken);
        foreach (var retention in db.Retentions)
        {
            var (found, deleted) = await retention.Delete(db, now, max, cancellationToken);
            if (deleted > 0)
            {
                logger.LogInformation("{Count} ended {Workflow} of {Module} are deleted, because KeepEnded is over.", deleted, retention.Workflow, db.Module);
            }

            most = Math.Max(most, Math.Max(found, deleted));
        }

        return most;
    }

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
        var isGivenUp = false;
        try
        {
            foreach (var subscription in _subscriptions[(envelope.Name, envelope.Version)].OrderBy(_slow.ContainsKey))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var delivery = await Deliver(subscription, envelope, cancellationToken);
                isGivenUp |= delivery is Delivery.Dead;
                outcome = Combine(outcome, delivery, subscription.Handler);
            }
        }
        catch (OperationCanceledException) when (isGivenUp && cancellationToken.IsCancellationRequested)
        {
            // This attempt has to count, or the next one would look like a new beginning to the handler that gave up.
            return new Delivery.Retry("Was interrupted after a handler had given up.");
        }

        return outcome;
    }

    public async Task<Delivery> GiveUp(EventEnvelope envelope, Delivery.Dead reason, CancellationToken cancellationToken)
    {
        var subscriptions = _subscriptions[(envelope.Name, envelope.Version)].ToList();
        Delivery outcome = subscriptions is [] ? reason : new Delivery.Done();
        foreach (var subscription in subscriptions)
        {
            outcome = Combine(outcome, await subscription.GiveUp(scopes, envelope, reason), subscription.Handler);
        }

        return outcome;
    }

    /// <summary>The event is tried again as long as one handler needs it. After that it is dead if one gave it up.</summary>
    private static Delivery Combine(Delivery all, Delivery one, string handler)
    {
        var outcome = (all, one) switch
        {
            (_, Delivery.Retry retry) => retry with { Reason = $"{handler}: {retry.Reason}" },
            (Delivery.Retry, _) => all,
            (_, Delivery.Dead dead) => dead with { Reason = $"{handler}: {dead.Reason}" },
            (Delivery.Dead, _) => all,
            (Delivery.Done { Skipped: not null, IsExpected: false }, Delivery.Done { IsExpected: true }) => all,
            (_, Delivery.Done { Skipped: { } reason } skipped) => skipped with { Skipped = $"{handler}: {reason}" },
            _ => all,
        };
        return outcome with { Pause = one.Pause is null || all.Pause > one.Pause ? all.Pause : one.Pause };
    }

    private async Task<Delivery> Deliver(
        EventSubscription subscription, EventEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            return await subscription.Handle(scopes, envelope, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not the handler, but what remembers how it ended.
            logger.LogError(exception, "The outcome of {Handler} for {Event} {Id} is lost.", subscription.Handler, envelope.Name, envelope.Id);
            var delivery = FailureRuntime.React(exception, [], []);
            return envelope.HasSecret ? FailureRuntime.WithoutMessage(delivery) : delivery;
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
    /// <param name="wrap">
    /// Puts behaviors around the handler and the commit. They are not asked about an event that is already handled, which comes
    /// again while another handler still needs it.
    /// </param>
    public static async Task<Delivery> Once(
        ModuleDbContext db,
        EventEnvelope envelope,
        string handler,
        TimeProvider clock,
        Func<Task<Delivery>> handle,
        CancellationToken cancellationToken,
        Func<Next<Delivery>, Next<Delivery>>? wrap = null)
    {
        if (await Find(db, envelope, handler, cancellationToken) is { } known)
        {
            return known;
        }

        return await (wrap is null ? Handled() : wrap(Handled)());

        Task<Delivery> Handled() => WorkRuntime.Run(db, async () =>
        {
            var delivery = await handle();
            if (delivery is not Delivery.Done { Skipped: null })
            {
                // Whoever has called the handler remembers why.
                return delivery;
            }

            db.Set<InboxRow>().Add(new InboxRow { EventId = envelope.Id, Handler = handler, HandledAt = clock.GetUtcNow() });
            return Delivery.From(await ((IUnitOfWork)db).Commit(cancellationToken));
        });
    }

    /// <inheritdoc cref="IInbox.Find"/>
    internal static async Task<Delivery?> Find(ModuleDbContext db, EventEnvelope envelope, string handler, CancellationToken cancellationToken)
    {
        var known = await Known(db, envelope, handler, cancellationToken);
        if (known is not Delivery.Dead || envelope.Attempt > 1)
        {
            return known;
        }

        // At once, because the next attempt would find it again if this one fails.
        await db.Set<InboxRow>().Where(row => row.EventId == envelope.Id && row.Handler == handler && row.Outcome == InboxOutcome.GaveUp)
            .ExecuteDeleteAsync(cancellationToken);
        return null;
    }

    internal static async Task<Delivery?> Known(ModuleDbContext db, EventEnvelope envelope, string handler, CancellationToken cancellationToken)
    {
        var row = await db.Set<InboxRow>().AsNoTracking()
            .FirstOrDefaultAsync(row => row.EventId == envelope.Id && row.Handler == handler, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var reason = row.Reason ?? "";
        var cause = row.FailureKind is null ? null : new Failure(row.FailureKind, reason);
        return row.Outcome switch
        {
            InboxOutcome.GaveUp => new Delivery.Dead(reason) { Cause = cause },
            InboxOutcome.Skipped => new Delivery.Done { Skipped = reason, Cause = cause, IsExpected = cause is null },
            _ => new Delivery.Done(),
        };
    }
}

/// <summary>The inbox of a module. Registered by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleInbox<TDb> : IInbox where TDb : ModuleDbContext
{
    public Task<Delivery?> Find(IServiceProvider services, EventEnvelope envelope, string handler, CancellationToken cancellationToken) =>
        Inbox.Find(services.GetRequiredService<TDb>(), envelope, handler, cancellationToken);

    public async Task<Delivery> Conclude(
        IServiceProvider services, EventEnvelope envelope, string handler, Delivery outcome, Func<IEvent?> raise, CancellationToken cancellationToken)
    {
        // It may have succeeded without knowing, if the answer to its commit was lost.
        var db = services.GetRequiredService<TDb>();
        if (await Inbox.Known(db, envelope, handler, cancellationToken) is { } known)
        {
            return known;
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        db.Set<InboxRow>().Add(new InboxRow
        {
            EventId = envelope.Id,
            Handler = handler,
            HandledAt = now,
            Outcome = outcome is Delivery.Dead ? InboxOutcome.GaveUp : InboxOutcome.Skipped,
            Reason = outcome is Delivery.Dead dead ? dead.Reason : ((Delivery.Done)outcome).Skipped,
            FailureKind = outcome.Cause?.Kind,
        });
        if (raise() is { } @event)
        {
            db.Publish(@event, now);
        }

        // Another worker was faster if it is a conflict, so what counts is what that one has saved.
        var saved = await ((IUnitOfWork)db).Commit(cancellationToken);
        return saved.Succeeded
            ? outcome
            : await Inbox.Known(db, envelope, handler, cancellationToken) ?? throw new InvalidOperationException($"{saved}");
    }
}
