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

    private readonly Dictionary<string, QueueOptions> _queues = [];

    internal IReadOnlyCollection<string> Queues => _queues.Keys;

    /// <summary>
    /// Sets how the jobs with this <see cref="JobAttribute.Queue"/> run, in every module that has some. What is not set is the same
    /// as for all other work.
    /// </summary>
    public WorkerOptions Queue(string name, Action<QueueOptions> configure)
    {
        if (!_queues.TryGetValue(name, out var queue))
        {
            _queues[name] = queue = new QueueOptions();
        }

        configure(queue);
        return this;
    }

    internal QueueSettings For(string? queue)
    {
        var own = queue is null ? null : _queues.GetValueOrDefault(queue);
        return new(own?.Parallelism ?? 1, own?.LeaseDuration ?? LeaseDuration, own?.MaxAttempts ?? MaxAttempts, own?.RetryDelay ?? RetryDelay);
    }

    /// <summary>Some values would stop all work, or give it up without trying, and nothing would say why.</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        foreach (var queue in _queues.Keys.Prepend(null))
        {
            For(queue).Validate();
        }

        if (KeepDone is { } keep)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(keep, TimeSpan.Zero, nameof(KeepDone));
        }
    }
}

/// <summary>How the jobs of one queue run, where that differs from <see cref="WorkerOptions"/>.</summary>
public sealed class QueueOptions
{
    /// <summary>How many jobs may run at the same time, on each host and in each module. One if not set.</summary>
    public int Parallelism { get; set; } = 1;

    /// <inheritdoc cref="WorkerOptions.LeaseDuration"/>
    public TimeSpan? LeaseDuration { get; set; }

    /// <inheritdoc cref="WorkerOptions.MaxAttempts"/>
    public int? MaxAttempts { get; set; }

    /// <inheritdoc cref="WorkerOptions.RetryDelay"/>
    public Func<int, TimeSpan>? RetryDelay { get; set; }
}

internal sealed record QueueSettings(int Parallelism, TimeSpan LeaseDuration, int MaxAttempts, Func<int, TimeSpan> RetryDelay)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseDuration, TimeSpan.FromDays(49));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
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
/// <param name="Queue">The name of its table, followed by its own name if the table holds several, such as <c>jobs.reports</c>.</param>
/// <param name="Dead">Work that was given up.</param>
/// <param name="Overdue">Work that should have run by now, for example because no worker is running.</param>
public sealed record QueueStatus(string Module, string Queue, int Dead, int Overdue);

/// <summary>Claims due rows with a lease, runs them and records the outcome. Delivery is at least once.</summary>
/// <param name="queue">Which part of the table this is about, or null for everything that belongs to no other.</param>
public abstract class LeasedQueue<TDb, TRow>(
    IServiceScopeFactory scopes, TimeProvider clock, WorkerOptions options, ILogger logger, string? queue = null) : IModulePump, IQueueControl
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    private static readonly TimeSpan CleaningInterval = TimeSpan.FromMinutes(1);

    private readonly QueueSettings _settings = options.For(queue);

    private DateTimeOffset _nextCleaning;

    protected TimeProvider Clock { get; } = clock;

    protected IServiceScopeFactory Scopes { get; } = scopes;

    protected string? Queue { get; } = queue;

    protected abstract Task<Delivery> Run(TRow row, CancellationToken cancellationToken);

    /// <summary>The rows of this queue, if others share its table.</summary>
    protected virtual IQueryable<TRow> Mine(TDb db) => db.Set<TRow>();

    protected virtual Task Prepare(TDb db, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called when a row is done or dead for good.</summary>
    protected virtual Task Ended(TDb db, TRow row) => Task.CompletedTask;

    public async Task<int> RunOnce(CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        await Prepare(db, cancellationToken);

        var settled = 0;
        if (_settings.Parallelism > 1)
        {
            var rows = await Claim(db, _settings.Parallelism, cancellationToken);
            settled = (await Task.WhenAll(rows.Select(row => ProcessApart(row, cancellationToken)))).Count(isSettled => isSettled);
        }
        else
        {
            var rows = await Claim(db, options.BatchSize, cancellationToken);
            try
            {
                foreach (var row in rows)
                {
                    settled += await Process(db, row, cancellationToken) ? 1 : 0;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The rest of the batch need not wait for its lease to expire either.
                var token = rows[0].LeaseToken;
                await Release(db.Set<TRow>().Where(row => row.LeaseToken == token));
                throw;
            }
        }

        await Clean(db, cancellationToken);
        return settled;
    }

    /// <summary>
    /// Works until the host stops. Takes only as many rows as can start at once, so that whatever is claimed also runs, and takes
    /// the next as soon as one of them has ended.
    /// </summary>
    internal async Task Serve(CancellationToken stoppingToken)
    {
        var running = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before looking, so a commit in the meantime is not missed.
            Task? signal = WorkSignal.For(typeof(TDb)).Next;
            try
            {
                await using var scope = Scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TDb>();
                await Prepare(db, stoppingToken);

                var rows = await Claim(db, _settings.Parallelism - running.Count, stoppingToken);
                running.AddRange(rows.Select(row => Watched(ProcessApart(row, stoppingToken))));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The queue {Queue} of {Database} failed and will try again.", Queue, typeof(TDb).Name);
                signal = null;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // After a failure only time helps, not more work. Without a free slot only an end does.
            var poll = Task.Delay(options.PollInterval, Clock, stoppingToken);
            await Task.WhenAny(running.Count == _settings.Parallelism ? running : [signal ?? poll, poll, .. running]);
            running.RemoveAll(task => task.IsCompleted);
        }

        await Task.WhenAll(running);

        async Task Watched(Task work)
        {
            try
            {
                await work;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // Its outcome could not be recorded, so it is tried again after its lease.
                logger.LogError(exception, "A job in the queue {Queue} of {Database} was lost sight of.", Queue, typeof(TDb).Name);
            }
        }
    }

    /// <summary>In a scope and on a thread of its own, because several run at once.</summary>
    private Task<bool> ProcessApart(TRow row, CancellationToken cancellationToken) => Task.Run(
        async () =>
        {
            await using var scope = Scopes.CreateAsyncScope();
            return await Process(scope.ServiceProvider.GetRequiredService<TDb>(), row, cancellationToken);
        },
        CancellationToken.None);

    /// <summary>Runs one row. False if another worker has taken it over.</summary>
    private async Task<bool> Process(TDb db, TRow row, CancellationToken cancellationToken)
    {
        // A settled row never has this many attempts, so the last one ended together with its worker.
        var attempts = row.Attempts;
        var neverEnded = attempts >= _settings.MaxAttempts;
        Delivery delivery;

        // Counted from before the lease starts, so that it never ends after it.
        using var lease = new CancellationTokenSource(_settings.LeaseDuration, Clock);
        try
        {
            if (!neverEnded && !await Start(db, row, cancellationToken))
            {
                return false;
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
        WorkObserver.Current?.Invoke(db.Module, row, delivery);
        return true;
    }

    public async Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var limit = Clock.GetUtcNow() - overdueAfter;
        return new QueueStatus(
            db.Module,
            db.Set<TRow>().EntityType.GetTableName() + (Queue is null ? "" : $".{Queue}"),
            await Mine(db).CountAsync(row => row.DoneAt == null && row.DeadAt != null, cancellationToken),
            await Mine(db).CountAsync(row => row.DoneAt == null && row.DeadAt == null && row.DueAt < limit, cancellationToken));
    }

    async Task<DateTimeOffset?> IQueueControl.NextDue(CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var now = Clock.GetUtcNow();
        var open = Mine(scope.ServiceProvider.GetRequiredService<TDb>()).Where(row => row.DoneAt == null && row.DeadAt == null);

        // Work that is due but leased, for example by a host that is gone, waits for the end of the lease.
        var due = await open.Where(row => row.DueAt > now && (row.LeaseUntil == null || row.LeaseUntil <= row.DueAt))
            .MinAsync(row => (DateTimeOffset?)row.DueAt, cancellationToken);
        var free = await open.Where(row => row.LeaseUntil > now && row.LeaseUntil > row.DueAt)
            .MinAsync(row => row.LeaseUntil, cancellationToken);
        return due is null || free < due ? free : due;
    }

    async Task IQueueControl.Clear(CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        await Clear(scope.ServiceProvider.GetRequiredService<TDb>(), cancellationToken);
    }

    private protected virtual Task Clear(TDb db, CancellationToken cancellationToken) => Mine(db).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Deletes what was finished before the given time, at most <paramref name="max"/> rows, and returns how many.</summary>
    protected virtual Task<int> DeleteDone(TDb db, DateTimeOffset before, int max, CancellationToken cancellationToken) =>
        db.Set<TRow>().Where(row => row.DoneAt != null && row.DoneAt < before)
            .OrderBy(row => row.DoneAt).Take(max).ExecuteDeleteAsync(cancellationToken);

    private async Task Clean(TDb db, CancellationToken cancellationToken)
    {
        const int max = 1000;
        var now = Clock.GetUtcNow();

        // One of the queues does it for the whole table.
        if (options.KeepDone is not { } keep || now < _nextCleaning || Queue is not null)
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
        DateTimeOffset? until = Clock.GetUtcNow() + _settings.LeaseDuration;
        row.Attempts++;
        return await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.LeaseUntil, until).SetProperty(r => r.Attempts, row.Attempts),
            cancellationToken) == 1;
    }

    /// <summary>
    /// A shutdown is not the fault of the work it interrupts: the attempt does not count, and it does not have to wait for the
    /// lease to expire. Not cancelled itself, because the shutdown has already begun.
    /// </summary>
    private static async Task GiveBack(TDb db, TRow row, int attempts)
    {
        var mine = db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken);
        await mine.ExecuteUpdateAsync(set => set.SetProperty(r => r.Attempts, attempts), CancellationToken.None);
        await Release(mine);
    }

    private static Task Release(IQueryable<TRow> rows) => rows.ExecuteUpdateAsync(
        set => set.SetProperty(row => row.LeaseToken, (Guid?)null).SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
        CancellationToken.None);

    /// <summary>
    /// Asks the work to stop when its lease ends, because it holds up everything behind it. Work that does not listen is not
    /// left behind: it may just be slow, and trying it again would run it twice at once.
    /// </summary>
    private async Task<Delivery> TryRun(TRow row, CancellationToken lease, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease, cancellationToken);
        await using var warning = lease.Register(() => logger.LogWarning(
            "{Queue} {Id} ({Name}) is asked to stop, because its lease of {Lease} is over.", typeof(TRow).Name, row.Id, row.Name, _settings.LeaseDuration));
        Delivery delivery;
        try
        {
            delivery = await Run(row, stop.Token);
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            delivery = new Delivery.Retry($"Did not finish within its lease of {_settings.LeaseDuration}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Queue} {Id} failed on attempt {Attempt}.", typeof(TRow).Name, row.Id, row.Attempts);
            delivery = new Delivery.Retry($"{exception.GetType().Name}: {exception.Message}");
        }

        return delivery is Delivery.Retry last && row.Attempts >= _settings.MaxAttempts ? GiveUp(row, last.Reason) : delivery;
    }

    private static Delivery GiveUp(TRow row, string reason) => new Delivery.Dead($"Gave up after {row.Attempts} attempts. {reason}");

    private async Task<List<TRow>> Claim(TDb db, int max, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        var available = Mine(db).AsNoTracking().Where(row =>
            row.DoneAt == null && row.DeadAt == null && row.DueAt <= now
            && (row.LeaseUntil == null || row.LeaseUntil <= now));

        var ids = await available.OrderBy(row => row.DueAt).ThenBy(row => row.Id)
            .Select(row => row.Id).Take(max).ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return [];
        }

        // The update repeats the availability check, so of two workers that saw the same row only one gets it.
        Guid? token = Guid.NewGuid();
        DateTimeOffset? until = now + _settings.LeaseDuration;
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
                now.Value + _settings.RetryDelay(row.Attempts)),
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
