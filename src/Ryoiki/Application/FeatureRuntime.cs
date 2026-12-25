using System.ComponentModel;
using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Ryoiki;

/// <summary>Called by generated features and handlers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FeatureRuntime
{
    /// <summary>
    /// Runs a feature that commits. Whatever it staged before it failed or threw is forgotten, because the next commit in
    /// this scope would save it.
    /// </summary>
    public static async Task<Result<TResponse>> Run<TResponse>(
        string module, string feature, IUnitOfWork unitOfWork, Next<Result<TResponse>> run) where TResponse : notnull
    {
        var succeeded = false;
        try
        {
            var result = await Run(module, feature, run);
            succeeded = result.Succeeded;
            return result;
        }
        finally
        {
            if (!succeeded)
            {
                unitOfWork.Discard();
            }
        }
    }

    /// <summary>The outermost step of a feature: traces it and turns a denied caller into an error.</summary>
    public static Task<Result<TResponse>> Run<TResponse>(string module, string feature, Next<Result<TResponse>> run)
        where TResponse : notnull => Telemetry.Feature(module, feature, () => Run(run));

    public static async Task<Result<TResponse>> Run<TResponse>(Next<Result<TResponse>> run) where TResponse : notnull
    {
        try
        {
            return await run();
        }
        catch (AccessDeniedException)
        {
            return new Error.Forbidden();
        }
    }

    /// <summary>
    /// Whether a commit failed because someone else was faster, so that the same feature may succeed from the start. An error that the
    /// application has named itself, such as a name that is taken, stays.
    /// </summary>
    public static bool StartsOver(Result committed, IUnitOfWork unitOfWork)
    {
        if (!committed.TryGetValue(out Error? error) || error is not Error.Conflict { Code: "conflict" })
        {
            return false;
        }

        unitOfWork.Reset();
        return true;
    }

    /// <summary>
    /// Compares what was loaded with the version that the caller has seen. Whoever has seen none can only create one, if that is
    /// possible at all. Otherwise nothing was said about it.
    /// </summary>
    /// <param name="mayCreate">Whether the feature also runs without the aggregate.</param>
    /// <param name="isPrecondition">Whether it came from an <c>If-Match</c> header.</param>
    public static Result CheckVersion<TAggregate, TId>(
        IAggregateStore<TAggregate, TId> store, TAggregate? loaded, long? seen, bool mayCreate, bool isPrecondition = false)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
    {
        var isCurrent = (loaded, seen) switch
        {
            (null, null) => true,
            (null, _) => false,
            (_, null) => !mayCreate,
            var (aggregate, version) => store.IsAt(aggregate, version.Value),
        };
        var reason = $"Someone else changed this {typeof(TAggregate).Name} in the meantime.";
        return isCurrent ? Result.Ok : isPrecondition ? new Error.Conflict(reason, Error.Conflict.PreconditionFailed) : new Error.Conflict(reason);
    }

    /// <summary>Stages decisions that commit together. Two about the same aggregate would undo each other.</summary>
    public static Result<IReadOnlyList<TState>> SaveAll<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store, AllOrNothing<TState> decisions)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate =>
        StageAll<TAggregate, TId, TState>(decisions, store.Save, state => state);

    /// <inheritdoc cref="SaveAll{TAggregate, TId, TState}"/>
    public static Result<IReadOnlyList<Removed<TState>>> RemoveAll<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store, AllOrNothing<Removed<TState>> decisions)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate =>
        StageAll<TAggregate, TId, Removed<TState>>(decisions, store.Remove, removed => removed.State);

    private static Result<IReadOnlyList<T>> StageAll<TAggregate, TId, T>(
        AllOrNothing<T> decisions, Func<Decision<T>, Result<T>> stage, Func<T, TAggregate> about)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where T : class
    {
        var staged = new List<T>();
        var ids = new HashSet<TId>();
        foreach (var decision in decisions.Decisions)
        {
            if (decision is Decision<T>.Accepted accepted && !ids.Add(about(accepted.State).Id))
            {
                return new Result<IReadOnlyList<T>>(Twice<TAggregate>());
            }

            var result = stage(decision);
            if (result.TryGetValue(out Error? error))
            {
                return new Result<IReadOnlyList<T>>(error);
            }

            result.TryGetValue(out T? value);
            staged.Add(value!);
        }

        return new Result<IReadOnlyList<T>>(staged);
    }

    /// <summary>Fails if an aggregate is among them twice.</summary>
    public static Result CheckDistinct<TAggregate, TId>(params IEnumerable<TAggregate> decided)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
    {
        var ids = new HashSet<TId>();
        return decided.All(aggregate => ids.Add(aggregate.Id)) ? Result.Ok : Twice<TAggregate>();
    }

    private static Error.Conflict Twice<TAggregate>() => new($"The same {typeof(TAggregate).Name} cannot be changed twice at once.");

    /// <summary>
    /// Saves decisions one by one, so one that is rejected, conflicts or cannot be stored does not hold back the others. Of
    /// several about the same aggregate only the first counts: the others were made without knowing about it and would undo it.
    /// </summary>
    public static Task CommitEach<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store,
        IUnitOfWork unitOfWork,
        IEnumerable<Decision<TState>> decisions,
        IReadOnlyList<TAggregate> loaded,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate =>
        CommitEach(store, unitOfWork, decisions, store.Save, state => state, loaded, loggers, cancellationToken);

    /// <summary>The same for decisions that remove an aggregate.</summary>
    public static Task RemoveEach<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store,
        IUnitOfWork unitOfWork,
        IEnumerable<Decision<Removed<TState>>> decisions,
        IReadOnlyList<TAggregate> loaded,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate =>
        CommitEach(store, unitOfWork, decisions, store.Remove, removed => removed.State, loaded, loggers, cancellationToken);

    private static async Task CommitEach<TAggregate, TId, T>(
        IAggregateStore<TAggregate, TId> store,
        IUnitOfWork unitOfWork,
        IEnumerable<Decision<T>> decisions,
        Func<Decision<T>, Result<T>> stage,
        Func<T, TAggregate> about,
        IReadOnlyList<TAggregate> loaded,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where T : class
    {
        var decided = new HashSet<TId>();
        foreach (var decision in decisions)
        {
            var staged = decision is Decision<T>.Accepted accepted && Outdated(about(accepted.State).Id) is { } outdated
                ? outdated
                : stage(decision);
            try
            {
                if (!staged.TryGetValue(out Error? error) && !(await unitOfWork.Commit(cancellationToken)).TryGetValue(out error))
                {
                    continue;
                }

                loggers.CreateLogger(typeof(FeatureRuntime)).LogWarning(
                    "Skipped one {Aggregate} in a batch. {Code}: {Reason}", typeof(TAggregate).Name, error!.Code, error.Message);
            }
            catch (Exception exception) when (IsRefused(exception))
            {
                // The next commit would try to save it again.
                unitOfWork.Discard();
                loggers.CreateLogger(typeof(FeatureRuntime)).LogError(
                    exception, "Skipped one {Aggregate} in a batch, because the database does not accept it.", typeof(TAggregate).Name);
            }
        }

        // An instance shows what the handler saw. Something it called may have changed the aggregate since then.
        Error? Outdated(TId id)
        {
            if (!decided.Add(id))
            {
                return Twice<TAggregate>();
            }

            foreach (var seen in loaded.Where(aggregate => aggregate.Id.Equals(id)))
            {
                if (store.Guard(seen).TryGetValue(out Error? stale))
                {
                    return stale;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Classes 22 and 23 of the SQL-standard codes: a value that does not fit, or a constraint that it breaks. That is about
    /// this one decision and would be the same next time. Anything else, such as an outage, would hit the others as well.
    /// </summary>
    private static bool IsRefused(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbException { SqlState: ['2', '2' or '3', ..] })
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Holds back the jobs of a handler that returns a list of decisions. They belong to the handler, so they must neither be
/// lost with a decision that conflicts nor saved with the first one that does not. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class QueuedJobs : IJobScheduler
{
    /// <summary>In order, because a job can be queued after others with the same key were cancelled.</summary>
    private readonly List<Action<IJobScheduler>> _calls = [];

    public void Enqueue(string job, object? args, DateTimeOffset due, string? key = null, DateTimeOffset? expires = null) =>
        _calls.Add(scheduler => scheduler.Enqueue(job, args, due, key, expires));

    public void Cancel(string job, string key) => _calls.Add(scheduler => scheduler.Cancel(job, key));

    public void Reschedule(string job, string key, DateTimeOffset due, DateTimeOffset? expires = null) =>
        _calls.Add(scheduler => scheduler.Reschedule(job, key, due, expires));

    public void MoveTo(IJobScheduler scheduler)
    {
        foreach (var call in _calls)
        {
            call(scheduler);
        }

        _calls.Clear();
    }
}
