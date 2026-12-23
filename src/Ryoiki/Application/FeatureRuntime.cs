using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Ryoiki;

/// <summary>Called by generated features and handlers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FeatureRuntime
{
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

    /// <summary>Saves decisions one by one, so a rejected or conflicting one does not hold back the others.</summary>
    public static async Task CommitEach<TAggregate, TId, TState>(
        IAggregateStore<TAggregate, TId> store,
        IUnitOfWork unitOfWork,
        IEnumerable<Decision<TState>> decisions,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
        where TState : class, TAggregate
    {
        foreach (var decision in decisions)
        {
            var staged = store.Save(decision);
            if (!staged.TryGetValue(out Error? error) && !(await unitOfWork.Commit(cancellationToken)).TryGetValue(out error))
            {
                continue;
            }

            loggers.CreateLogger(typeof(FeatureRuntime)).LogWarning(
                "Skipped one {Aggregate} in a batch. {Code}: {Reason}", typeof(TAggregate).Name, error!.Code, error.Message);
        }
    }
}
