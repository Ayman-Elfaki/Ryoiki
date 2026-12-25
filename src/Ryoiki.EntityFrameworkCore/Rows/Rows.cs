using System.ComponentModel;
using System.Linq.Expressions;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>A generated, mutable image of stored data. Only generated code writes to it (RYK006).</summary>
public interface IRow;

/// <summary>The root row of an aggregate.</summary>
public interface IAggregateRow : IRow
{
    string State { get; }

    /// <summary>The concurrency token. Changes on every save, even when only children changed.</summary>
    long Version { get; set; }
}

/// <summary>The root row of an aggregate that is <see cref="AggregateAttribute.Stamped"/>.</summary>
public interface IStampedRow : IAggregateRow
{
    DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it was last saved, also if only a child changed.</summary>
    DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The root row of a workflow.</summary>
public interface IWorkflowRow : IAggregateRow
{
    /// <summary>The version at which the current state was entered.</summary>
    long StateVersion { get; set; }
}

/// <summary>The root row of a workflow with a <see cref="WorkflowAttribute.KeepEnded"/>.</summary>
public interface IEndingWorkflowRow : IWorkflowRow
{
    /// <summary>When it entered a state that nothing leads out of. Null while it goes on.</summary>
    DateTimeOffset? EndedAt { get; set; }
}

/// <summary>The row of a child entity. Position keeps the order of the list it came from.</summary>
public interface IEntityRow : IRow
{
    int Position { get; set; }
}

/// <summary>Moves data between an aggregate and its row. Implemented by generated code.</summary>
public interface IRowMapper<TAggregate, TId, TRow>
    where TRow : class, IAggregateRow
{
    static abstract IQueryable<TRow> Include(IQueryable<TRow> rows);

    /// <summary>Whether loading takes several queries, one per list of children.</summary>
    static virtual bool IsSplit => false;

    static abstract Expression<Func<TRow, TId>> Id { get; }

    static abstract TRow Create(TId id);

    static abstract TAggregate ToDomain(TRow row);

    static abstract void Apply(TRow row, TAggregate aggregate, ChildRows children);

    /// <summary>Empties the lists of children before the row is deleted, because some may move to another aggregate.</summary>
    static virtual void Release(TRow row, ChildRows children)
    {
    }

    static virtual IReadOnlyList<StateTimeout> Timeouts(TAggregate aggregate) => [];

    /// <summary>Whether a <see cref="StateTimeout"/> can have an <see cref="StateTimeout.At"/>.</summary>
    static virtual bool HasDeadlines => true;

    /// <summary>Whether nothing leads out of a state. Only asked about workflows that are deleted after they have ended.</summary>
    static virtual bool IsEnded(string state) => false;

    /// <summary>The row that remembers a step of a workflow. Null if it has no <see cref="WorkflowAttribute.History"/>.</summary>
    /// <param name="row">After the step.</param>
    /// <param name="from">The state before it. Null if it started the workflow.</param>
    /// <param name="trigger">The event or timeout that led to it, if there was one.</param>
    static virtual IRow? Step(TRow row, string? from, string? trigger, DateTimeOffset at) => null;
}

/// <summary>A job to schedule for a state of a workflow.</summary>
/// <param name="After">How long after entering the state, or null if the state has a deadline of its own.</param>
/// <param name="At">That deadline, or null if there is none at the moment.</param>
public sealed record StateTimeout(string Job, TimeSpan? After, DateTimeOffset? At = null);

/// <summary>Support for generated mappers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RowMapping
{
    /// <summary>Reads a column that the stored state requires.</summary>
    public static T Require<T>(T? value, string aggregate, string column) where T : struct =>
        value ?? throw new CorruptStateException(aggregate, $"{column} is missing.");

    /// <inheritdoc cref="Require{T}(T?, string, string)"/>
    public static T Require<T>(T? value, string aggregate, string column) where T : class =>
        value ?? throw new CorruptStateException(aggregate, $"{column} is missing.");

    /// <summary>
    /// Makes child rows match the entities: same identity is updated, the rest is added, moved here or removed. A removed row
    /// lets go of its own children with <paramref name="release"/>, because they may have moved elsewhere.
    /// </summary>
    public static void Sync<TRow, TEntity>(
        List<TRow> rows,
        IReadOnlyList<TEntity> entities,
        ChildRows children,
        Func<TRow, Guid> key,
        Func<TEntity, ChildRows, TRow> create,
        Action<TRow, TEntity, ChildRows> apply,
        Action<TRow, ChildRows>? release = null)
        where TRow : class, IEntityRow
        where TEntity : class, IEntity
    {
        var existing = rows.ToDictionary(key);
        for (var position = 0; position < entities.Count; position++)
        {
            var entity = entities[position];
            if (existing.Remove(entity.Key, out var row))
            {
                children.Stays(row);
                children.Touches(row);
            }
            else
            {
                rows.Add(row = create(entity, children));
            }

            row.Position = position;
            apply(row, entity, children);
        }

        foreach (var orphan in existing.Values)
        {
            rows.Remove(orphan);
            children.Touches(orphan);
            if (!children.HasMoved(orphan))
            {
                release?.Invoke(orphan, children);
            }
        }

        children.Synced(rows);
    }

    public static IEnumerable<TEntity> Restore<TRow, TEntity>(List<TRow> rows, Func<TRow, TEntity> toDomain)
        where TRow : IEntityRow =>
        rows.OrderBy(row => row.Position).Select(toDomain);
}
