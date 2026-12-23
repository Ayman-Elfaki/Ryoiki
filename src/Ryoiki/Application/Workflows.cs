using System.ComponentModel;

namespace Ryoiki;

/// <summary>The arguments of a scheduled workflow timeout.</summary>
public sealed record TimeoutArgs(Guid Id, long StateVersion);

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

    public static async Task<Delivery> Expire<TWorkflow, TId, TState>(
        IWorkflowStore<TWorkflow, TId> store,
        TimeoutArgs args,
        Func<TState, Decision<TWorkflow>> expire,
        CancellationToken cancellationToken)
        where TWorkflow : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TWorkflow =>
        await store.FindUnmoved<TState>(TId.From(args.Id), args.StateVersion, cancellationToken) is { } state
            ? Settle(store.Update(expire(state)))
            : new Delivery.Done();

    private static Delivery Settle<T>(Result<T> result) where T : notnull =>
        result.TryGetValue(out Error? error) ? Delivery.From(error) : new Delivery.Done();
}
