using System.ComponentModel;

namespace Ryoiki;

/// <summary>The arguments of a scheduled workflow timeout.</summary>
/// <param name="At">The deadline that the state had, in microseconds, or null for a fixed time after entering it.</param>
public sealed record TimeoutArgs(Guid Id, long StateVersion, DateTimeOffset? At = null);

/// <summary>Runs workflow transitions. Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WorkflowRuntime
{
    /// <param name="start">Starts a new instance, or null if this event does not start one.</param>
    /// <param name="advance">Moves an instance on, or returns null if its state does not handle this event.</param>
    /// <param name="isEarly">Whether a state that this one can lead to handles this event.</param>
    public static async Task<Delivery> Deliver<TWorkflow, TId>(
        IWorkflowStore<TWorkflow, TId> store,
        TId id,
        string eventName,
        Func<Decision<TWorkflow>>? start,
        Func<TWorkflow, Decision<TWorkflow>?> advance,
        Func<TWorkflow, bool> isEarly,
        CancellationToken cancellationToken)
        where TWorkflow : class, IAggregate<TId>
        where TId : struct, IId<TId>
    {
        var current = await store.Find(id, cancellationToken);
        if (current is null)
        {
            return start is null
                ? new Delivery.Retry($"No {typeof(TWorkflow).Name} {id} exists yet for {eventName}.")
                : Settle(store.Add(start()));
        }

        return advance(current) switch
        {
            { } decision => Settle(store.Update(decision)),
            null when start is not null => new Delivery.Done(),
            null when isEarly(current) => new Delivery.Retry(
                $"{typeof(TWorkflow).Name}.{current.GetType().Name} does not handle {eventName} yet."),
            null => new Delivery.Dead($"{typeof(TWorkflow).Name}.{current.GetType().Name} does not handle {eventName}."),
        };
    }

    /// <summary>In UTC and with the precision that the database keeps, because a stored deadline is compared with a new one.</summary>
    public static DateTimeOffset InMicroseconds(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    /// <param name="deadline">Reads the deadline of the state, or null for a fixed time after entering it.</param>
    public static async Task<Delivery> Expire<TWorkflow, TId, TState>(
        IWorkflowStore<TWorkflow, TId> store,
        TimeoutArgs args,
        Func<TState, DateTimeOffset?>? deadline,
        Func<TState, Decision<TWorkflow>> expire,
        CancellationToken cancellationToken)
        where TWorkflow : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TWorkflow
    {
        return await store.FindUnmoved<TState>(TId.From(args.Id), args.StateVersion, cancellationToken) is { } state && IsCurrent(state)
            ? Settle(store.Update(expire(state)))
            : new Delivery.Done();

        // Without a time it was queued when the method still used After, and nothing else would end the wait.
        bool IsCurrent(TState state) => deadline is null || args.At is null
            || (deadline(state) is { } at && InMicroseconds(at) == args.At);
    }

    private static Delivery Settle<T>(Result<T> result) where T : notnull =>
        result.TryGetValue(out Error? error) ? Delivery.From(error) : new Delivery.Done();
}
