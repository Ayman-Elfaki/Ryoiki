using System.ComponentModel;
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
        string module, string feature, IUnitOfWork unitOfWork, Next<TResponse> run) where TResponse : notnull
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
    public static Task<Result<TResponse>> Run<TResponse>(string module, string feature, Next<TResponse> run)
        where TResponse : notnull => Telemetry.Feature(module, feature, () => Run(run));

    public static async Task<Result<TResponse>> Run<TResponse>(Next<TResponse> run) where TResponse : notnull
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
    /// Saves decisions one by one, so a rejected or conflicting one does not hold back the others. Of several about the
    /// same aggregate only the first counts: the others were made without knowing about it and would undo it.
    /// </summary>
    public static async Task CommitEach<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store,
        IUnitOfWork unitOfWork,
        IEnumerable<Decision<TState>> decisions,
        IReadOnlyList<TAggregate> loaded,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate
    {
        var decided = new HashSet<TId>();
        foreach (var decision in decisions)
        {
            var staged = decision is Decision<TState>.Accepted accepted && Outdated(accepted.State.Id) is { } outdated
                ? outdated
                : store.Save(decision);
            if (!staged.TryGetValue(out Error? error) && !(await unitOfWork.Commit(cancellationToken)).TryGetValue(out error))
            {
                continue;
            }

            loggers.CreateLogger(typeof(FeatureRuntime)).LogWarning(
                "Skipped one {Aggregate} in a batch. {Code}: {Reason}", typeof(TAggregate).Name, error!.Code, error.Message);
        }

        // An instance shows what the handler saw. Something it called may have changed the aggregate since then.
        Error? Outdated(TId id)
        {
            if (!decided.Add(id))
            {
                return new Error.Conflict($"The same {typeof(TAggregate).Name} cannot be changed twice at once.");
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
}

/// <summary>
/// Holds back the jobs of a handler that returns a list of decisions. They belong to the handler, so they must neither be
/// lost with a decision that conflicts nor saved with the first one that does not. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class QueuedJobs : IJobScheduler
{
    private readonly List<(string Job, object? Args, DateTimeOffset Due)> _jobs = [];

    public void Enqueue(string job, object? args, DateTimeOffset due) => _jobs.Add((job, args, due));

    public void MoveTo(IJobScheduler scheduler)
    {
        foreach (var (job, args, due) in _jobs)
        {
            scheduler.Enqueue(job, args, due);
        }

        _jobs.Clear();
    }
}
