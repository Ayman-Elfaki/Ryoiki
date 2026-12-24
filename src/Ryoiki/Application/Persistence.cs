namespace Ryoiki;

/// <summary>
/// Loads and stages aggregates. <c>Add</c> and <c>Update</c> take decisions, never bare states, so events always reach
/// the outbox. Nothing is written until the pipeline commits.
/// </summary>
public interface IAggregateStore<TAggregate, TId>
    where TAggregate : class, IAggregate<TId>
    where TId : struct, IId<TId>
{
    /// <summary>The aggregate in whatever state it is in, or null.</summary>
    Task<TAggregate?> Find(TId id, CancellationToken cancellationToken);

    /// <summary>The aggregate in one state: not found if missing, a conflict if it is in another state.</summary>
    Task<Result<TState>> Load<TState>(TId id, CancellationToken cancellationToken) where TState : class, TAggregate;

    /// <summary>The single match: not found if there is none, unexpected if there are several.</summary>
    Task<Result<TState>> Find<TState>(ISpecification<TState> specification, CancellationToken cancellationToken)
        where TState : class, TAggregate;

    /// <summary>Up to <paramref name="max"/> matches, ordered by ID.</summary>
    Task<IReadOnlyList<TState>> List<TState>(
        ISpecification<TState> specification, int max, CancellationToken cancellationToken) where TState : class, TAggregate;

    /// <summary>Stages a new aggregate.</summary>
    Result<TState> Add<TState>(Decision<TState> decision) where TState : class, TAggregate;

    /// <summary>Stages a change to an aggregate loaded in this unit of work.</summary>
    Result<TState> Update<TState>(Decision<TState> decision) where TState : class, TAggregate;

    /// <summary>Stages a change if this very aggregate was loaded in this unit of work, otherwise a new aggregate.</summary>
    Result<TState> Save<TState>(Decision<TState> decision) where TState : class, TAggregate;

    /// <summary>Stages the deletion of an aggregate loaded in this unit of work.</summary>
    Result<Removed<TState>> Remove<TState>(Decision<Removed<TState>> decision) where TState : class, TAggregate;

    /// <summary>
    /// Stages a check that an aggregate loaded in this unit of work is still as it was. If someone changed it in the
    /// meantime, the commit is a conflict, because what was decided rests on it. If it changed within this unit of work,
    /// for example because another feature was called, that is already known and the result is a conflict.
    /// </summary>
    Result Guard(TAggregate aggregate);

    /// <summary>Whether an aggregate had this version when it was loaded in this unit of work.</summary>
    bool IsAt(TAggregate aggregate, long version);
}

/// <summary>Also knows how long a workflow has been in its state, so late timeouts can be ignored.</summary>
public interface IWorkflowStore<TWorkflow, TId> : IAggregateStore<TWorkflow, TId>
    where TWorkflow : class, IAggregate<TId>
    where TId : struct, IId<TId>
{
    /// <summary>The workflow, unless it has left the state it entered at <paramref name="stateVersion"/>.</summary>
    Task<TState?> FindUnmoved<TState>(TId id, long stateVersion, CancellationToken cancellationToken)
        where TState : class, TWorkflow;

    /// <summary>The event or timeout that the next decisions are made for, for a workflow with a <see cref="WorkflowAttribute.History"/>.</summary>
    string? Trigger
    {
        get => null;
        set { }
    }
}

/// <summary>A module's pending changes. Committed once by the generated pipeline.</summary>
public interface IUnitOfWork
{
    /// <summary>Writes everything staged. A concurrent change is an <see cref="Error.Conflict"/>.</summary>
    Task<Result> Commit(CancellationToken cancellationToken);

    /// <summary>Forgets everything staged but not committed.</summary>
    void Discard();

    /// <summary>Also forgets what was loaded, so that it is read again.</summary>
    void Reset() => Discard();
}

/// <summary>Stored data that no longer fits the domain model.</summary>
public sealed class CorruptStateException(string aggregate, string detail)
    : Exception($"Stored {aggregate} cannot be restored: {detail}");
