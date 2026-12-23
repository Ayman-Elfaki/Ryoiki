using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>How background work is polled, leased and retried.</summary>
public sealed class WorkerOptions
{
    /// <summary>Turn off to drive the queues yourself, as tests do.</summary>
    public bool Enabled { get; set; } = true;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long one event or job may run before another worker may start it again.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    public int BatchSize { get; set; } = 20;

    public int MaxAttempts { get; set; } = 8;

    /// <summary>The wait after the given failed attempt, counted from 1.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 300));
}

/// <summary>A queue that can be drained step by step.</summary>
public interface IModulePump
{
    /// <summary>Processes one batch of due work and returns how many items it settled.</summary>
    Task<int> RunOnce(CancellationToken cancellationToken);
}

/// <summary>Claims due rows with a lease, runs them and records the outcome. Delivery is at least once.</summary>
public abstract class LeasedQueue<TDb, TRow>(
    IServiceScopeFactory scopes, TimeProvider clock, WorkerOptions options, ILogger logger) : IModulePump
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    protected TimeProvider Clock { get; } = clock;

    protected IServiceScopeFactory Scopes { get; } = scopes;

    protected abstract Task<Delivery> Run(TRow row, CancellationToken cancellationToken);

    protected virtual Task Prepare(TDb db, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<int> RunOnce(CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        await Prepare(db, cancellationToken);

        var rows = await Claim(db, cancellationToken);
        var settled = 0;
        foreach (var row in rows)
        {
            // A settled row never has this many attempts, so the last one ended together with its worker.
            if (row.Attempts >= options.MaxAttempts)
            {
                await Settle(db, row, new Delivery.Dead($"Gave up after {row.Attempts} attempts. The last one never ended."), cancellationToken);
                settled++;
            }
            else if (await Start(db, row, cancellationToken))
            {
                await Settle(db, row, await TryRun(row, cancellationToken), cancellationToken);
                settled++;
            }
        }

        return settled;
    }

    /// <summary>
    /// Counts the attempt and starts a new lease, so that each item gets a whole one however long those before it took.
    /// False if another worker has taken over in the meantime.
    /// </summary>
    private async Task<bool> Start(TDb db, TRow row, CancellationToken cancellationToken)
    {
        DateTimeOffset? until = Clock.GetUtcNow() + options.LeaseDuration;
        row.Attempts++;
        return await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.LeaseUntil, until).SetProperty(r => r.Attempts, row.Attempts),
            cancellationToken) == 1;
    }

    private async Task<Delivery> TryRun(TRow row, CancellationToken cancellationToken)
    {
        try
        {
            return await Run(row, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Queue} {Id} failed on attempt {Attempt}.", typeof(TRow).Name, row.Id, row.Attempts);
            return new Delivery.Retry($"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private async Task<List<TRow>> Claim(TDb db, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        var available = db.Set<TRow>().AsNoTracking().Where(row =>
            row.DoneAt == null && row.DeadAt == null && row.DueAt <= now
            && (row.LeaseUntil == null || row.LeaseUntil <= now));

        var ids = await available.OrderBy(row => row.DueAt).ThenBy(row => row.Id)
            .Select(row => row.Id).Take(options.BatchSize).ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return [];
        }

        // The update repeats the availability check, so of two workers that saw the same row only one gets it.
        Guid? token = Guid.NewGuid();
        DateTimeOffset? until = now + options.LeaseDuration;
        await available.Where(row => ids.Contains(row.Id)).ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.LeaseToken, token)
                .SetProperty(row => row.LeaseUntil, until),
            cancellationToken);

        return await db.Set<TRow>().AsNoTracking().Where(row => row.LeaseToken == token)
            .OrderBy(row => row.DueAt).ThenBy(row => row.Id).ToListAsync(cancellationToken);
    }

    private async Task Settle(TDb db, TRow row, Delivery delivery, CancellationToken cancellationToken)
    {
        DateTimeOffset? now = Clock.GetUtcNow();
        if (delivery is Delivery.Retry exhausted && row.Attempts >= options.MaxAttempts)
        {
            delivery = new Delivery.Dead($"Gave up after {row.Attempts} attempts. {exhausted.Reason}");
        }

        var (done, dead, failure, due) = delivery switch
        {
            Delivery.Done => (now, null, null, row.DueAt),
            Delivery.Retry retry => ((DateTimeOffset?)null, (DateTimeOffset?)null, (string?)retry.Reason,
                now.Value + options.RetryDelay(row.Attempts)),
            Delivery.Dead given => (null, now, given.Reason, row.DueAt),
        };

        if (delivery is Delivery.Dead)
        {
            logger.LogError("{Queue} {Id} was dead-lettered: {Reason}", typeof(TRow).Name, row.Id, failure);
        }

        // Only while the lease is still ours: a worker that lost it must not overwrite its successor.
        await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set
                .SetProperty(r => r.DoneAt, done)
                .SetProperty(r => r.DeadAt, dead)
                .SetProperty(r => r.Failure, failure)
                .SetProperty(r => r.DueAt, due)
                .SetProperty(r => r.LeaseToken, (Guid?)null)
                .SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null),
            cancellationToken);
    }
}
