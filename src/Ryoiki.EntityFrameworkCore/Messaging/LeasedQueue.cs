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

    /// <summary>
    /// How long to keep events and jobs that were given up. Null, the default, keeps them until someone deals with them through
    /// <see cref="IDeadWork"/>.
    /// </summary>
    public TimeSpan? KeepDead { get; set; }

    /// <summary>The wait after the given failed attempt, counted from 1.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 300));

    /// <summary>
    /// By which part a <see cref="RetryDelay"/> may be longer, at random, so that what failed together is not tried again together.
    /// 0 to wait exactly that long.
    /// </summary>
    public double Jitter { get; set; } = 0.2;

    /// <summary>When a queue pauses because too much fails in it. Never if not set.</summary>
    public Breaker? Breaker { get; set; }

    private readonly Dictionary<string, QueueOptions> _queues = [];
    private readonly List<FailureRule> _rules = [];

    internal IReadOnlyList<FailureRule> Rules => _rules;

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

    /// <summary>
    /// Says what to do when an event handler or job throws this or something derived from it. The most specific exception counts, and
    /// an <c>[OnError]</c> on the handler or job comes before this.
    /// </summary>
    /// <param name="pause">How long the queue waits. Only for <see cref="Reaction.Pause"/>, which needs it.</param>
    public WorkerOptions OnError<TException>(Reaction reaction, TimeSpan? pause = null) where TException : Exception =>
        OnError(new FailureRule(reaction, Exception: typeof(TException), Pause: pause));

    /// <summary>The same for an error with this <see cref="Error.Code"/>.</summary>
    /// <inheritdoc cref="OnError{TException}(Reaction, TimeSpan?)"/>
    public WorkerOptions OnError(string code, Reaction reaction, TimeSpan? pause = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return OnError(new FailureRule(reaction, Code: code, Pause: pause));
    }

    private WorkerOptions OnError(FailureRule rule)
    {
        if (rule.Reaction == Reaction.Pause != rule.Pause > TimeSpan.Zero)
        {
            throw new ArgumentException("Reaction.Pause needs to know how long, and no other reaction does.");
        }

        if (_rules.Any(other => other.Exception == rule.Exception && other.Code == rule.Code))
        {
            throw new ArgumentException($"There is already a rule for {rule.Exception?.Name ?? rule.Code}.");
        }

        _rules.Add(rule);
        return this;
    }

    internal QueueSettings For(string? queue)
    {
        var own = queue is null ? null : _queues.GetValueOrDefault(queue);
        return new(
            own?.Parallelism ?? 1, own?.LeaseDuration ?? LeaseDuration, own?.MaxAttempts ?? MaxAttempts, own?.RetryDelay ?? RetryDelay,
            Jitter, own?.Breaker ?? Breaker);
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

        if (KeepDead is { } keepDead)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(keepDead, TimeSpan.Zero, nameof(KeepDead));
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

    /// <inheritdoc cref="WorkerOptions.Breaker"/>
    public Breaker? Breaker { get; set; }
}

internal sealed record QueueSettings(
    int Parallelism, TimeSpan LeaseDuration, int MaxAttempts, Func<int, TimeSpan> RetryDelay, double Jitter, Breaker? Breaker)
{
    public TimeSpan Delay(int attempt) => RetryDelay(attempt) * (1 + (Random.Shared.NextDouble() * Jitter));

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseDuration, TimeSpan.FromDays(49));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(Jitter);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Jitter, 10);
        Breaker?.Validate();
    }
}

/// <summary>Claims due rows with a lease, runs them and records the outcome. Delivery is at least once.</summary>
/// <param name="queue">Which part of the table this is about, or null for everything that belongs to no other.</param>
public abstract class LeasedQueue<TDb, TRow>(
    IServiceScopeFactory scopes, TimeProvider clock, WorkerOptions options, ILogger logger, string? queue = null) : IModulePump, IQueueControl
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    private static readonly TimeSpan CleaningInterval = TimeSpan.FromMinutes(1);

    private readonly QueueSettings _settings = options.For(queue);
    private readonly QueuePause _pause = new(options.For(queue).Breaker, clock);

    private DateTimeOffset _nextCleaning;

    protected TimeProvider Clock { get; } = clock;

    protected IServiceScopeFactory Scopes { get; } = scopes;

    protected string? Queue { get; } = queue;

    private protected int MaxAttempts => _settings.MaxAttempts;

    /// <summary>The rules of the host.</summary>
    private protected IReadOnlyList<FailureRule> Rules => options.Rules;

    protected abstract Task<Delivery> Run(TRow row, CancellationToken cancellationToken);

    /// <summary>
    /// Ends work whose attempts have run out. If this throws, the work is not dead yet, and this is called again later.
    /// </summary>
    private protected virtual Task<Delivery> GiveUp(TRow row, Delivery.Dead reason, CancellationToken cancellationToken) =>
        Task.FromResult<Delivery>(reason);

    /// <summary>The event that tells others that a row is dead. Saved together with that.</summary>
    private protected virtual IEvent? GaveUp(TDb db, TRow row, Failure failure) => null;

    /// <summary>The rows of this queue, if others share its table.</summary>
    protected virtual IQueryable<TRow> Mine(TDb db) => db.Set<TRow>();

    protected virtual Task Prepare(TDb db, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called when a row is done or dead for good, unless it was not even meant to run.</summary>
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
                    if (_pause.Until is not null)
                    {
                        await ReleaseAll(rows);
                        break;
                    }

                    settled += await Process(db, row, cancellationToken) ? 1 : 0;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseAll(rows);
                throw;
            }
        }

        await Clean(db, cancellationToken);
        return settled;

        // The rest of the batch need not wait for its lease to expire.
        Task ReleaseAll(List<TRow> rows)
        {
            var token = rows[0].LeaseToken;
            return Release(db.Set<TRow>().Where(row => row.LeaseToken == token));
        }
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
        // Its last attempt ended together with its worker, or could not be recorded.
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

            delivery = await Telemetry.Background(db.Module, row.Name, row.TraceParent, async () =>
            {
                var outcome = neverEnded
                    ? new Delivery.Retry("The last one never ended.") { Cause = new("interrupted", "The last attempt never ended.") }
                    : await TryRun(row, lease.Token, cancellationToken);
                return outcome is Delivery.Retry last && row.Attempts >= _settings.MaxAttempts
                    ? await TryGiveUp(row, last, cancellationToken)
                    : outcome;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await GiveBack(db, row, attempts);
            throw;
        }

        if (_pause.Add(delivery) is { } until)
        {
            logger.LogWarning("The queue {Queue} of {Module} is paused until {Until}, because of {Name}.", TableName(db), db.Module, until, row.Name);
        }

        await Settle(db, row, delivery);
        WorkObserver.Current?.Invoke(db.Module, row, delivery);
        return true;
    }

    public async Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var now = Clock.GetUtcNow();
        var limit = now - overdueAfter;
        var counts = await Mine(db).Where(row => row.DoneAt == null).GroupBy(row => 1).Select(rows => new
        {
            Waiting = rows.Count(row => row.DeadAt == null && row.DueAt <= now),
            Scheduled = rows.Count(row => row.DeadAt == null && row.DueAt > now),
            Dead = rows.Count(row => row.DeadAt != null),
            Overdue = rows.Count(row => row.DeadAt == null && row.DueAt < limit),
        }).FirstOrDefaultAsync(cancellationToken);
        return new QueueStatus(
            db.Module, TableName(db), counts?.Waiting ?? 0, counts?.Scheduled ?? 0, counts?.Dead ?? 0, counts?.Overdue ?? 0, _pause.Until);
    }

    private string TableName(TDb db) => db.Set<TRow>().EntityType.GetTableName() + (Queue is null ? "" : $".{Queue}");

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
        var next = due is null || free < due ? free : due;

        // During a pause what was due before it waits as well, and nothing runs until its end.
        return _pause.Until is { } until && (next < until || (next is null && await open.AnyAsync(cancellationToken))) ? until : next;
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

    /// <summary>The same for what says itself how long it is needed.</summary>
    private protected virtual Task<int> DeleteExpired(TDb db, DateTimeOffset now, int max, CancellationToken cancellationToken) => Task.FromResult(0);

    /// <summary>
    /// Deletes what was given up before the given time. In two steps, because someone may try it again in the meantime, and then the
    /// second one has to see that.
    /// </summary>
    private async Task<int> DeleteDead(TDb db, DateTimeOffset before, int max, CancellationToken cancellationToken)
    {
        var dead = db.Set<TRow>().Where(row => row.DoneAt == null && row.DeadAt != null && row.DeadAt < before);
        var ids = await dead.OrderBy(row => row.DeadAt).Select(row => row.Id).Take(max).ToListAsync(cancellationToken);
        if (ids.Count > 0)
        {
            var deleted = await dead.Where(row => ids.Contains(row.Id)).ExecuteDeleteAsync(cancellationToken);
            logger.LogWarning("{Count} dead rows of {Queue} in {Module} are deleted, because KeepDead is over.", deleted, typeof(TRow).Name, db.Module);
        }

        return ids.Count;
    }

    private async Task Clean(TDb db, CancellationToken cancellationToken)
    {
        const int max = 1000;
        var now = Clock.GetUtcNow();

        // One of the queues does it for the whole table. During a shutdown it can wait.
        if (now < _nextCleaning || Queue is not null || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var deleted = await DeleteExpired(db, now, max, cancellationToken);
        if (options.KeepDone is { } keep)
        {
            deleted = Math.Max(deleted, await DeleteDone(db, now - keep, max, cancellationToken));
        }

        if (options.KeepDead is { } keepDead)
        {
            deleted = Math.Max(deleted, await DeleteDead(db, now - keepDead, max, cancellationToken));
        }

        // A full batch means there is more, which the next run takes.
        _nextCleaning = deleted < max ? now + CleaningInterval : now;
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
            var problem = $"Did not finish within its lease of {_settings.LeaseDuration}.";
            delivery = new Delivery.Retry(problem) { Cause = new("timed_out", problem) };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Queue} {Id} failed on attempt {Attempt}.", typeof(TRow).Name, row.Id, row.Attempts);
            delivery = FailureRuntime.React(exception, [], []);
        }

        return delivery;
    }

    private async Task<Delivery> TryGiveUp(TRow row, Delivery.Retry last, CancellationToken cancellationToken)
    {
        var dead = new Delivery.Dead($"Gave up after {row.Attempts} attempts. {last.Reason}") { Cause = last.Cause, Pause = last.Pause };
        try
        {
            return await GiveUp(row, dead, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // It has no attempt left, so the next worker that gets it only does this again.
            logger.LogError(exception, "{Queue} {Id} could not be given up and will be asked again.", typeof(TRow).Name, row.Id);
            return new Delivery.Retry($"{dead.Reason} That could not be recorded yet. {exception.GetType().Name}: {exception.Message}") { Cause = last.Cause, Pause = last.Pause };
        }
    }

    private async Task<List<TRow>> Claim(TDb db, int max, CancellationToken cancellationToken)
    {
        if (_pause.Until is not null)
        {
            return [];
        }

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
            Delivery.Done finished => (now, null, finished.Skipped, row.DueAt),
            Delivery.Retry retry => ((DateTimeOffset?)null, (DateTimeOffset?)null, (string?)retry.Reason,
                now.Value + Longer(_settings.Delay(row.Attempts), retry.Pause)),
            Delivery.Dead given => (null, now, given.Reason, row.DueAt),
        };
        var kind = failure is null ? null : delivery.Cause?.Kind ?? (delivery is Delivery.Dead ? Failure.Unknown : null);

        if (delivery is Delivery.Dead)
        {
            logger.LogError("{Queue} {Id} was dead-lettered: {Reason}", typeof(TRow).Name, row.Id, failure);
        }
        else if (delivery is Delivery.Done { IsExpected: true })
        {
            logger.LogInformation("{Queue} {Id} ({Name}) was not needed: {Reason}", typeof(TRow).Name, row.Id, row.Name, failure);
        }
        else if (delivery is Delivery.Done { Skipped: not null })
        {
            logger.LogWarning("{Queue} {Id} was skipped: {Reason}", typeof(TRow).Name, row.Id, failure);
        }

        var raised = delivery is Delivery.Dead ? GaveUp(db, row, delivery.Cause ?? new Failure(Failure.Unknown, failure!)) : null;
        var settled = raised is null ? await Write() : await WriteWith(raised);
        if (settled && delivery is not (Delivery.Retry or Delivery.Done { IsExpected: true }))
        {
            await Ended(db, row);
        }

        // Only while the lease is still ours: a worker that lost it must not overwrite its successor. Not cancelled by a
        // shutdown, because the work is done and would run again.
        async Task<bool> Write() => await db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken).ExecuteUpdateAsync(
            set => set
                .SetProperty(r => r.DoneAt, done)
                .SetProperty(r => r.DeadAt, dead)
                .SetProperty(r => r.Failure, failure)
                .SetProperty(r => r.FailureKind, kind)
                .SetProperty(r => r.DueAt, due)
                .SetProperty(r => r.LeaseToken, (Guid?)null)
                .SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null),
            CancellationToken.None) == 1;

        // Both or neither. If only the answer to the commit is lost, the second try finds that the lease is gone and adds nothing.
        async Task<bool> WriteWith(IEvent @event)
        {
            try
            {
                return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    db.Reset();
                    await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
                    if (!await Write())
                    {
                        return false;
                    }

                    db.Publish(@event, now.Value, row.TraceParent);
                    await db.SaveChangesAsync(CancellationToken.None);
                    await transaction.CommitAsync(CancellationToken.None);
                    return true;
                });
            }
            finally
            {
                db.Reset();
                WorkSignal.For(typeof(TDb)).Set();
            }
        }

        static TimeSpan Longer(TimeSpan delay, TimeSpan? pause) => pause > delay ? pause.Value : delay;
    }
}
