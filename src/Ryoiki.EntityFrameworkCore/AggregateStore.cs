using System.ComponentModel;
using System.Linq.Expressions;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using IsolationLevel = System.Data.IsolationLevel;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Keeps aggregates in rows. Registered by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public class AggregateStore<TDb, TAggregate, TId, TRow, TMapper>(TDb db, TimeProvider clock, ILoggerFactory loggers)
    : IAggregateStore<TAggregate, TId>
    where TDb : ModuleDbContext
    where TAggregate : class, IAggregate<TId>
    where TId : struct, IId<TId>
    where TRow : class, IAggregateRow
    where TMapper : IRowMapper<TAggregate, TId, TRow>
{
    private static readonly CompiledQuery<Func<TDb, TId, CancellationToken, Task<TRow?>>> ById = new(CompileById);

    /// <summary>The version that each loaded instance shows. The row itself moves on when something else commits it.</summary>
    private readonly Dictionary<TAggregate, long> _versions = new(ReferenceEqualityComparer.Instance);

    /// <inheritdoc cref="IWorkflowStore{TWorkflow,TId}.Trigger"/>
    public string? Trigger { get; set; }

    private IQueryable<TRow> Rows => RowsOf(db);

    public async Task<TAggregate?> Find(TId id, CancellationToken cancellationToken) =>
        await FindRow(id, cancellationToken) is { } row ? ToDomain(row) : null;

    public async Task<Result<TState>> Load<TState>(TId id, CancellationToken cancellationToken)
        where TState : class, TAggregate =>
        await Find(id, cancellationToken) switch
        {
            null => new Error.NotFound(typeof(TAggregate).Name),
            TState state => state,
            var other => WrongState<TState>(id, other),
        };

    public async Task<Result<TState>> Find<TState>(
        ISpecification<TState> specification, CancellationToken cancellationToken) where TState : class, TAggregate =>
        await List(specification, 2, cancellationToken) switch
        {
            [] => new Error.NotFound(typeof(TAggregate).Name),
            [var single] => single,
            _ => new Error.Unexpected($"{specification.GetType().Name} matched more than one {typeof(TAggregate).Name}."),
        };

    public async Task<IReadOnlyList<TState>> List<TState>(
        ISpecification<TState> specification, int max, CancellationToken cancellationToken) where TState : class, TAggregate
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var rows = await AtOnce(
            token => Rows
                .Where(SpecificationTranslator.Translate<TRow, TState>(specification))
                .OrderBy(TMapper.Id)
                .Take(max)
                .ToListAsync(token),
            cancellationToken);
        return [.. rows.Select(row => (TState)ToDomain(row))];
    }

    public Result<TState> Add<TState>(Decision<TState> decision) where TState : class, TAggregate => decision switch
    {
        Decision<TState>.Accepted accepted => Stage(accepted, db.Set<TRow>().Add(TMapper.Create(accepted.State.Id)).Entity),
        Decision<TState>.Rejected rejected => rejected.Error,
    };

    public Result<TState> Update<TState>(Decision<TState> decision) where TState : class, TAggregate => decision switch
    {
        Decision<TState>.Accepted accepted => Stage(
            accepted,
            Loaded(accepted.State.Id)?.Entity ?? throw new InvalidOperationException(
                $"{typeof(TAggregate).Name} {accepted.State.Id} was not loaded in this unit of work. Use Add for a new one.")),
        Decision<TState>.Rejected rejected => rejected.Error,
    };

    public Result<TState> Save<TState>(Decision<TState> decision) where TState : class, TAggregate =>
        decision is Decision<TState>.Accepted accepted && Loaded(accepted.State.Id) is not null
            ? Update(decision)
            : Add(decision);

    public Result<Removed<TState>> Remove<TState>(Decision<Removed<TState>> decision) where TState : class, TAggregate
    {
        if (decision is not Decision<Removed<TState>>.Accepted accepted)
        {
            return ((Decision<Removed<TState>>.Rejected)decision).Error;
        }

        var id = accepted.State.State.Id;
        var row = Loaded(id)?.Entity ?? throw new InvalidOperationException(
            $"{typeof(TAggregate).Name} {id} was not loaded in this unit of work, so it cannot be removed.");
        db.Children.Touches(row);
        TMapper.Release(row, db.Children);
        db.Set<TRow>().Remove(row);
        var now = clock.GetUtcNow();
        db.Touch(typeof(TAggregate), now);
        Publish(accepted.Events, now);
        return accepted.State;
    }

    /// <remarks>
    /// Writes the version that is already there, but only where it still is. That finds a change by someone else, and
    /// two decisions that only read the aggregate do not get in each other's way. If it is saved as well, nothing is added.
    /// </remarks>
    public Result Guard(TAggregate aggregate)
    {
        var version = LoadedVersion(aggregate);

        // The original version, because what this decision itself saves has already raised the current one. A row that is
        // gone or new was discarded after a conflict.
        if (Loaded(aggregate.Id) is not { State: not EntityState.Added } entry || Version(entry).OriginalValue != version)
        {
            return new Error.Conflict($"This {typeof(TAggregate).Name} was changed while it was being decided about.");
        }

        // Deleting a row checks its version anyway.
        if (entry.State != EntityState.Deleted)
        {
            Version(entry).IsModified = true;
        }

        return Result.Ok;
    }

    public bool IsAt(TAggregate aggregate, long version) => LoadedVersion(aggregate) == version;

    private long LoadedVersion(TAggregate aggregate) => _versions.TryGetValue(aggregate, out var version)
        ? version
        : throw new InvalidOperationException(
            $"{typeof(TAggregate).Name} {aggregate.Id} was not loaded in this unit of work, so its version is not known.");

    protected Task<TRow?> FindRow(TId id, CancellationToken cancellationToken) =>
        AtOnce(token => ById.For(db)(db, id, token), cancellationToken);

    /// <summary>
    /// Lets several queries see the same moment. Otherwise someone could save between them, and the children would belong to
    /// another version than the aggregate. A transaction that is already there decides for itself.
    /// </summary>
    private Task<T> AtOnce<T>(Func<CancellationToken, Task<T>> query, CancellationToken cancellationToken)
    {
        if (!TMapper.IsSplit || db.Database.CurrentTransaction is not null || db.Database.GetEnlistedTransaction() is not null
            || Transaction.Current is not null)
        {
            return query(cancellationToken);
        }

        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(
            async token =>
            {
                var known = strategy.RetriesOnFailure ? Tracked().ToHashSet(ReferenceEqualityComparer.Instance) : null;
                try
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
                    var result = await query(token);
                    await transaction.CommitAsync(token);
                    return result;
                }
                catch when (known is not null)
                {
                    // The next attempt must not find half of this one.
                    foreach (var entity in Tracked().Where(entity => !known.Contains(entity)).ToList())
                    {
                        db.Entry(entity).State = EntityState.Detached;
                    }

                    throw;
                }
            },
            cancellationToken);

        IEnumerable<object> Tracked() => db.ChangeTracker
            .GetEntriesForState(added: true, modified: true, deleted: true, unchanged: true).Select(entry => entry.Entity);
    }

    private static IQueryable<TRow> RowsOf(DbContext db) => TMapper.Include(db.Set<TRow>()).AsTracking();

    /// <summary>Written by hand, because an expression cannot call the mapper.</summary>
    private static Func<TDb, TId, CancellationToken, Task<TRow?>> CompileById(ModuleDbContext first)
    {
        var db = Expression.Parameter(typeof(TDb), "db");
        var id = Expression.Parameter(typeof(TId), "id");
        var token = Expression.Parameter(typeof(CancellationToken), "token");
        var key = TMapper.Id;
        var rows = new AnyDatabase(Expression.Call(db, nameof(DbContext.Set), [typeof(TRow)])).Visit(RowsOf(first).Expression);
        var row = Expression.Call(
            typeof(Queryable), nameof(Queryable.SingleOrDefault), [typeof(TRow)], rows,
            Expression.Quote(Expression.Lambda<Func<TRow, bool>>(Expression.Equal(key.Body, id), key.Parameters)));
        return EF.CompileAsyncQuery(Expression.Lambda<Func<TDb, TId, CancellationToken, TRow?>>(row, db, id, token));
    }

    /// <summary>Takes the database that a query was written with out of it.</summary>
    private sealed class AnyDatabase(Expression rows) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node) => node is EntityQueryRootExpression ? rows : base.VisitExtension(node);
    }

    private static PropertyEntry<TRow, long> Version(EntityEntry<TRow> row) => row.Property<long>(nameof(IAggregateRow.Version));

    private TAggregate ToDomain(TRow row)
    {
        var aggregate = TMapper.ToDomain(row);
        _versions[aggregate] = Version(db.Children.Undetected(() => db.Entry(row))).OriginalValue;
        return aggregate;
    }

    /// <summary>EF Core would look for changes in everything it tracks each time, although a row that was loaded or added is always known.</summary>
    private EntityEntry<TRow>? Loaded(TId id) => db.Children.Undetected(() => db.Set<TRow>().Local.FindEntry(id));

    /// <summary>Says which state it is only in the log: nobody has checked yet whether the caller may know.</summary>
    private Error.Conflict WrongState<TState>(TId id, TAggregate found)
    {
        loggers.CreateLogger(typeof(AggregateStore<,,,,>)).LogInformation(
            "{Aggregate} {Id} is {State} but must be {Expected}.", typeof(TAggregate).Name, id, found.GetType().Name, typeof(TState).Name);
        return new Error.Conflict($"This is not possible in the current state of the {typeof(TAggregate).Name}.");
    }

    private TState Stage<TState>(Decision<TState>.Accepted decision, TRow row) where TState : class, TAggregate
    {
        var now = clock.GetUtcNow();
        var previous = row.State;
        var isNew = row.Version == 0;
        var deadlines = TMapper.HasDeadlines && row is IWorkflowRow && !isNew ? Deadlines(TMapper.ToDomain(row)) : [];
        db.Children.Touches(row);
        db.Touch(typeof(TAggregate), now);
        TMapper.Apply(row, decision.State, db.Children);
        if (row is IStampedRow stamped)
        {
            stamped.CreatedAt = isNew ? now : stamped.CreatedAt;
            stamped.UpdatedAt = now;
        }

        // A deleted workflow may start again with the same ID. Timeouts that the old one has left behind must not take it for theirs, so
        // the versions of the new one are greater than all of the old.
        row.Version = isNew && row is IEndingWorkflowRow ? (now - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond : row.Version + 1;

        if (row is IWorkflowRow workflow)
        {
            var isEntered = row.State != previous;
            if (row is IEndingWorkflowRow ending)
            {
                ending.EndedAt = !TMapper.IsEnded(row.State) ? null : isEntered ? now : ending.EndedAt ?? now;
            }

            if (TMapper.Step(row, isNew ? null : previous, Trigger, now) is { } step)
            {
                db.Add(step);
            }

            workflow.StateVersion = isEntered ? row.Version : workflow.StateVersion;
            foreach (var timeout in TMapper.Timeouts(decision.State).Where(timeout => isEntered && timeout.After is not null))
            {
                db.Schedule(timeout.Job, new TimeoutArgs(decision.State.Id.Value, workflow.StateVersion), now + timeout.After!.Value, now);
            }

            // The job of a deadline that has moved stays in the queue and finds out for itself.
            foreach (var (job, at) in Deadlines(decision.State).Where(deadline => isEntered || !deadlines.Contains(deadline)))
            {
                db.Schedule(job, new TimeoutArgs(decision.State.Id.Value, workflow.StateVersion, at), at, now);
            }
        }

        Publish(decision.Events, now);
        return decision.State;
    }

    private static List<(string Job, DateTimeOffset At)> Deadlines(TAggregate workflow) =>
        [.. TMapper.Timeouts(workflow).Where(timeout => timeout.At is not null)
            .Select(timeout => (timeout.Job, WorkflowRuntime.InMicroseconds(timeout.At!.Value)))];

    private void Publish(IReadOnlyList<IEvent> events, DateTimeOffset now)
    {
        foreach (var @event in events)
        {
            db.Publish(@event, now);
        }
    }
}

/// <summary>Keeps workflows in rows. Registered by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class WorkflowStore<TDb, TWorkflow, TId, TRow, TMapper>(TDb db, TimeProvider clock, ILoggerFactory loggers)
    : AggregateStore<TDb, TWorkflow, TId, TRow, TMapper>(db, clock, loggers), IWorkflowStore<TWorkflow, TId>
    where TDb : ModuleDbContext
    where TWorkflow : class, IAggregate<TId>
    where TId : struct, IId<TId>
    where TRow : class, IWorkflowRow
    where TMapper : IRowMapper<TWorkflow, TId, TRow>
{
    public async Task<TState?> FindUnmoved<TState>(TId id, long stateVersion, CancellationToken cancellationToken)
        where TState : class, TWorkflow =>
        await FindRow(id, cancellationToken) is { } row && row.StateVersion == stateVersion
            ? TMapper.ToDomain(row) as TState
            : null;
}
