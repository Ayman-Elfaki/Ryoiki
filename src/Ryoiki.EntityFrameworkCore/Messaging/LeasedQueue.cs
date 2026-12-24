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

    /// <summary>
    /// How long one event or job may run. Then its <see cref="CancellationToken"/> is cancelled and another worker may start
    /// it again. At most 49 days.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    public int BatchSize { get; set; } = 20;

    public int MaxAttempts { get; set; } = 16;

    /// <summary>
    /// How long to keep finished events and jobs, and the proof that a handler has seen an event. Null keeps them forever.
    /// Must be longer than an event can still be retried, because without that proof its handlers run again.
    /// </summary>
    public TimeSpan? KeepDone { get; set; }

    /// <summary>The wait after the given failed attempt, counted from 1.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 300));

    /// <summary>Some values would stop all work, or give it up without trying, and nothing would say why.</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseDuration, TimeSpan.FromDays(49));
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
        if (KeepDone is { } keep)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(keep, TimeSpan.Zero, nameof(KeepDone));
        }
    }
}

/// <summary>A queue that can be drained step by step.</summary>
public interface IModulePump
{
    /// <summary>Processes one batch of due work and returns how many items it settled.</summary>
    Task<int> RunOnce(CancellationToken cancellationToken);

    /// <summary>Counts the work that needs attention.</summary>
    Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken);
}

/// <summary>The state of one queue.</summary>
/// <param name="Dead">Work that was given up.</param>
/// <param name="Overdue">Work that should have run by now, for example because no worker is running.</param>
public sealed record QueueStatus(string Module, string Queue, int Dead, int Overdue);

/// <summary>Claims due rows with a lease, runs them and records the outcome. Delivery is at least once.</summary>
public abstract class LeasedQueue<TDb, TRow>(
    IServiceScopeFactory scopes, TimeProvider clock, WorkerOptions options, ILogger logger) : IModulePump
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    private static readonly TimeSpan CleaningInterval = TimeSpan.FromMinutes(1);

    private DateTimeOffset _nextCleaning;

    protected TimeProvider Clock { get; } = clock;

    protected IServiceScopeFactory Scopes { get; } = scopes;

    protected abstract Task<Delivery> Run(TRow row, CancellationToken cancellationToken);

    protected virtual Task Prepare(TDb db, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called when a row is done or dead for good.</summary>
    protected virtual Task Ended(TDb db, TRow row) => Task.CompletedTask;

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
            var attempts = row.Attempts;
            var neverEnded = attempts >= options.MaxAttempts;
            Delivery delivery;

            // Counted from before the lease starts, so that it never ends after it.
            using var lease = new CancellationTokenSource(options.LeaseDuration, Clock);
            try
            {
                if (!neverEnded && !await Start(db, row, cancellationToken))
                {
                    continue;
                }

                delivery = await Telemetry.Background(db.Module, row.Name, row.TraceParent, () => neverEnded
                    ? Task.FromResult(GiveUp(row, "The last one never ended."))
                    : TryRun(row, lease.Token, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await GiveBack(db, row, attempts);
                throw;
            }

            await Settle(db, row, delivery);
            settled++;
        }

        await Clean(db, cancellationToken);
        return settled;
    }

    public async Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var limit = Clock.GetUtcNow() - overdueAfter;
        return new QueueStatus(
            db.Module,
            db.Set<TRow>().EntityType.GetTableName()!,
            await db.Set<TRow>().CountAsync(row => row.DoneAt == null && row.DeadAt != null, cancellationToken),
            await db.Set<TRow>().CountAsync(row => row.DoneAt == null && row.DeadAt == null && row.DueAt < limit, cancellationToken));
    }

    /// <summary>Deletes what was finished before the given time, at most <paramref name="max"/> rows, and returns how many.</summary>
    protected virtual Task<int> DeleteDone(TDb db, DateTimeOffset before, int max, CancellationToken cancellationToken) =>
        db.Set<TRow>().Where(row => row.DoneAt != null && row.DoneAt < before)
            .OrderBy(row => row.DoneAt).Take(max).ExecuteDeleteAsync(cancellationToken);

    private async Task Clean(TDb db, CancellationToken cancellationToken)
    {
        const int max = 1000;
        var now = Clock.GetUtcNow();
        if (options.KeepDone is not { } keep || now < _nextCleaning)
        {
            return;
        }

        // A full batch means there is more, which the next run takes.
        _nextCleaning = await DeleteDone(db, now - keep, max, cancellationToken) < max ? now + CleaningInterval : now;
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

    /// <summary>
    /// A shutdown is not the fault of the work it interrupts: the attempt does not count, and neither this row nor the rest
    /// of the batch has to wait for the lease to expire. Not cancelled itself, because the shutdown has already begun.
    /// </summary>
    private static async Task GiveBack(TDb db, TRow row, int attempts)
    {
        await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.Attempts, attempts), CancellationToken.None);
        await db.Set<TRow>().Where(r => r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.LeaseToken, (Guid?)null).SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null),
            CancellationToken.None);
    }

    /// <summary>
    /// Asks the work to stop when its lease ends, because it holds up everything behind it. Work that does not listen is not
    /// left behind: it may just be slow, and trying it again would run it twice at once.
    /// </summary>
    private async Task<Delivery> TryRun(TRow row, CancellationToken lease, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease, cancellationToken);
        await using var warning = lease.Register(() => logger.LogWarning(
            "{Queue} {Id} ({Name}) is asked to stop, because its lease of {Lease} is over.", typeof(TRow).Name, row.Id, row.Name, options.LeaseDuration));
        Delivery delivery;
        try
        {
            delivery = await Run(row, stop.Token);
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            delivery = new Delivery.Retry($"Did not finish within its lease of {options.LeaseDuration}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Queue} {Id} failed on attempt {Attempt}.", typeof(TRow).Name, row.Id, row.Attempts);
            delivery = new Delivery.Retry($"{exception.GetType().Name}: {exception.Message}");
        }

        return delivery is Delivery.Retry last && row.Attempts >= options.MaxAttempts ? GiveUp(row, last.Reason) : delivery;
    }

    private static Delivery GiveUp(TRow row, string reason) => new Delivery.Dead($"Gave up after {row.Attempts} attempts. {reason}");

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

        return await db.Set<TRow>().AsNoTracking().Where(row => ids.Contains(row.Id) && row.LeaseToken == token)
            .OrderBy(row => row.DueAt).ThenBy(row => row.Id).ToListAsync(cancellationToken);
    }

    private async Task Settle(TDb db, TRow row, Delivery delivery)
    {
        DateTimeOffset? now = Clock.GetUtcNow();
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

        // Only while the lease is still ours: a worker that lost it must not overwrite its successor. Not cancelled by a
        // shutdown, because the work is done and would run again.
        var settled = await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set
                .SetProperty(r => r.DoneAt, done)
                .SetProperty(r => r.DeadAt, dead)
                .SetProperty(r => r.Failure, failure)
                .SetProperty(r => r.DueAt, due)
                .SetProperty(r => r.LeaseToken, (Guid?)null)
                .SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null),
            CancellationToken.None);
        if (settled == 1 && delivery is not Delivery.Retry)
        {
            await Ended(db, row);
        }
    }
}
