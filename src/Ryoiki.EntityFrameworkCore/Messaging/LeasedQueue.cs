using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Claims due rows with a lease, runs them and records the outcome. Delivery is at least once.</summary>
/// <param name="queue">Which part of the table this is about, or null for everything that belongs to no other.</param>
public abstract class LeasedQueue<TDb, TRow>(
    IServiceScopeFactory scopes, TimeProvider clock, WorkerOptions options, ILogger logger, string? queue = null) : IModulePump, IQueueControl
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    /// <summary>The <see cref="QueueRow.FailureKind"/> of what has to run alone the next time, although it has not used up an attempt.</summary>
    private const string FailedBatch = "batch_failed";

    /// <summary>The scope of the lock of the host that cleans. No job has this name.</summary>
    private const string Cleaning = "*cleaning";

    private static readonly TimeSpan CleaningInterval = TimeSpan.FromMinutes(1);

    private readonly QueueSettings _settings = Settings(options, queue);
    private readonly QueuePause _pause = new(Settings(options, queue).Breaker, clock);

    private readonly KeyLocks _locks = new(logger);
    private readonly Permits _permits = new(clock);

    private DateTimeOffset _nextCleaning;

    protected TimeProvider Clock { get; } = clock;

    protected IServiceScopeFactory Scopes { get; } = scopes;

    protected string? Queue { get; } = queue;

    bool IQueueControl.IsParallel => _settings.Parallelism > 1;

    private protected int MaxAttempts => _settings.MaxAttempts;

    /// <summary>Until when nothing new starts, because of a pause or a limit. Null if it may.</summary>
    private DateTimeOffset? Waits
    {
        get
        {
            var limited = _permits.Until;
            var paused = _pause.Until;
            return limited <= Clock.GetUtcNow() || limited < paused ? paused : limited;
        }
    }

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

    /// <summary>What the keys of the rows mean. Nothing if not set.</summary>
    private protected virtual KeyRules Keys(TDb db) => KeyRules.None;

    /// <summary>How long a row may run.</summary>
    private protected virtual TimeSpan LeaseOf(TDb db, TRow row) => _settings.LeaseDuration;

    /// <summary>How many rows with the same name may run at once as one batch.</summary>
    private protected virtual int BatchOf(TDb db, TRow row) => 1;

    /// <summary>Runs a batch, which commits as a whole.</summary>
    /// <returns>How the batch ended, and for each row how it ended if that was not with the batch.</returns>
    private protected virtual Task<(Delivery Batch, IReadOnlyList<Delivery?> Apart)> RunTogether(IReadOnlyList<TRow> rows, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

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
            var claimed = await Claim(db, _settings.Parallelism, cancellationToken);
            settled = (await Task.WhenAll(claimed.Select(rows => ProcessApart(rows, cancellationToken)))).Sum();
        }
        else
        {
            var claimed = await Claim(db, options.BatchSize, cancellationToken);
            try
            {
                foreach (var rows in claimed)
                {
                    settled += await Process(db, rows, cancellationToken);
                    if (Waits is not null)
                    {
                        await Release(Leased(db, [.. claimed.SelectMany(rows => rows)]));
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The rest need not wait for its lease to expire.
                await Release(Leased(db, [.. claimed.SelectMany(rows => rows)]));
                throw;
            }
        }

        await Clean(db, cancellationToken);
        return settled;
    }

    /// <summary>
    /// Works until the host stops. Takes only as many rows or batches as can start at once, so that whatever is claimed also runs, and
    /// takes the next as soon as one of them has ended.
    /// </summary>
    public async Task Serve(CancellationToken stoppingToken)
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

                var claimed = await Claim(db, _settings.Parallelism - running.Count, stoppingToken);
                running.AddRange(claimed.Select(rows => Watched(ProcessApart(rows, stoppingToken))));
                await Clean(db, stoppingToken);

                // What fits into a batch leaves its slot to something else.
                if (running.Count < _settings.Parallelism && claimed.Any(rows => rows.Count > 1))
                {
                    continue;
                }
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
                logger.LogError(exception, "Work in the queue {Queue} of {Database} was lost sight of.", Queue, typeof(TDb).Name);
            }
        }
    }

    /// <summary>In a scope and on a thread of its own, because several run at once.</summary>
    private Task<int> ProcessApart(List<TRow> rows, CancellationToken cancellationToken) => Task.Run(
        async () =>
        {
            await using var scope = Scopes.CreateAsyncScope();
            return await Process(scope.ServiceProvider.GetRequiredService<TDb>(), rows, cancellationToken);
        },
        CancellationToken.None);

    /// <summary>Runs a batch, or a single row, and returns how many of them it settled.</summary>
    private async Task<int> Process(TDb db, List<TRow> rows, CancellationToken cancellationToken)
    {
        var settled = 0;
        var left = rows;
        if (rows.Count > 1)
        {
            (settled, left) = await ProcessTogether(db, rows, cancellationToken);
        }

        try
        {
            foreach (var row in left)
            {
                if (Waits is not null)
                {
                    await Release(Leased(db, left));
                    break;
                }

                settled += await Process(db, row, cancellationToken) ? 1 : 0;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Release(Leased(db, left));
            throw;
        }

        return settled;
    }

    /// <summary>Runs rows that nobody has tried yet as one batch.</summary>
    /// <returns>How many are settled, and those that have to run alone, because the batch failed.</returns>
    private async Task<(int Settled, List<TRow> Left)> ProcessTogether(TDb db, List<TRow> rows, CancellationToken cancellationToken)
    {
        var length = LeaseOf(db, rows[0]);
        using var lease = new CancellationTokenSource(length, Clock);
        var turns = new List<WorkLock>();
        try
        {
            var ready = new List<TRow>();
            foreach (var row in rows)
            {
                if (LockScope(db, row) is { } scope)
                {
                    if (await TakeTurn(db, row, scope, length, cancellationToken) is not { } turn)
                    {
                        await Release(Leased(db, row));
                        continue;
                    }

                    turns.Add(turn);
                }

                ready.Add(row);
            }

            DateTimeOffset? permit = null;
            if (ready.Count > 0 && _settings.Limit is { } limit && (permit = await _permits.Take(db, TableName(db), limit, cancellationToken)) is null)
            {
                await Release(Leased(db, ready));
                return (0, []);
            }

            // Saved before the start, so that if they end this process, each of them is alone the next time.
            ready = await Start(db, ready, length, cancellationToken);
            if (ready.Count == 0)
            {
                await _permits.Return(db, TableName(db), permit);
                return (0, []);
            }

            IReadOnlyList<Delivery?> apart = [];
            var batch = await Telemetry.Background(
                db.Module, rows[0].Name, ready[0].TraceParent,
                () => TryRun(
                    ready[0],
                    async stop =>
                    {
                        (var delivery, apart) = await RunTogether(ready, stop);
                        return delivery;
                    },
                    length, lease.Token, ready.Exists(row => row.Secret is not null), cancellationToken),
                [.. ready.Skip(1).Select(row => row.TraceParent)]);
            if (batch is not Delivery.Done { Skipped: null })
            {
                logger.LogWarning(
                    "A batch of {Count} {Name} failed, so each of them runs alone. {Reason}", ready.Count, rows[0].Name, (batch as Delivery.Retry)?.Reason);

                // As if they had not been tried, because most of them are not to blame. But they stay marked, because they may have to wait
                // before they can run alone, and must not be put into a batch again.
                ready.ForEach(row => row.Attempts = 0);
                var reason = $"Its batch failed. {(batch as Delivery.Retry)?.Reason}".TrimEnd();
                await Leased(db, ready).ExecuteUpdateAsync(
                    set => set
                        .SetProperty(row => row.Attempts, 0)
                        .SetProperty(row => row.Failure, reason)
                        .SetProperty(row => row.FailureKind, FailedBatch),
                    CancellationToken.None);
                return (0, ready);
            }

            var done = ready.Where((_, i) => apart[i] is null).ToList();
            DateTimeOffset? now = Clock.GetUtcNow();
            await Leased(db, done).ExecuteUpdateAsync(
                set => set
                    .SetProperty(row => row.DoneAt, now)
                    .SetProperty(row => row.Secret, row => row.Secret == null ? null : Secrets.Removed)
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
                CancellationToken.None);
            foreach (var (row, delivery) in ready.Zip(apart))
            {
                if (delivery is not null)
                {
                    await Settle(db, row, delivery);
                }

                _pause.Add(delivery ?? batch);
                WorkObserver.Current?.Invoke(new(db.Module, row, row.Attempts, delivery ?? batch));
            }

            if (done.Count == 0)
            {
                await _permits.Return(db, TableName(db), permit);
            }

            return (ready.Count, []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Leased(db, rows).ExecuteUpdateAsync(
                set => set
                    .SetProperty(row => row.Attempts, 0)
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
                CancellationToken.None);
            throw;
        }
        finally
        {
            foreach (var turn in turns)
            {
                await _locks.End(db, turn);
            }
        }
    }

    /// <summary>Runs one row. False if another worker has taken it over, or if it has to wait.</summary>
    private async Task<bool> Process(TDb db, TRow row, CancellationToken cancellationToken)
    {
        // Counted from before the lease starts, so that it never ends after it.
        var length = LeaseOf(db, row);
        using var lease = new CancellationTokenSource(length, Clock);
        WorkLock? turn = null;
        try
        {
            if (LockScope(db, row) is { } scope && (turn = await TakeTurn(db, row, scope, length, cancellationToken)) is null)
            {
                await Release(Leased(db, row));
                return false;
            }

            return await Process(db, row, length, lease.Token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Release(Leased(db, row));
            throw;
        }
        finally
        {
            // Not earlier: until its outcome is saved, the next one must not start.
            await _locks.End(db, turn);
        }
    }

    private async Task<bool> Process(TDb db, TRow row, TimeSpan length, CancellationToken lease, CancellationToken cancellationToken)
    {
        // Its last attempt ended together with its worker, or could not be recorded.
        var attempts = row.Attempts;
        var neverEnded = attempts >= _settings.MaxAttempts;
        DateTimeOffset? permit = null;
        Delivery delivery;
        try
        {
            if (!neverEnded)
            {
                if (_settings.Limit is { } limit && (permit = await _permits.Take(db, TableName(db), limit, cancellationToken)) is null)
                {
                    await Release(Leased(db, row));
                    return false;
                }

                if (!await Start(db, row, length, cancellationToken))
                {
                    await _permits.Return(db, TableName(db), permit);
                    return false;
                }
            }

            delivery = await Telemetry.Background(db.Module, row.Name, row.TraceParent, async () =>
            {
                var outcome = neverEnded
                    ? new Delivery.Retry("The last one never ended.") { Cause = new("interrupted", "The last attempt never ended.") }
                    : await TryRun(row, stop => Run(row, stop), length, lease, row.Secret is not null, cancellationToken);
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
        if (delivery is Delivery.Done { IsExpected: true })
        {
            await _permits.Return(db, TableName(db), permit);
        }

        WorkObserver.Current?.Invoke(new(db.Module, row, row.Attempts, delivery));
        return true;
    }

    private static IQueryable<TRow> Leased(TDb db, TRow row) => db.Set<TRow>().Where(r => r.Id == row.Id && r.LeaseToken == row.LeaseToken);

    /// <summary>Those of the rows whose lease is still ours.</summary>
    private static IQueryable<TRow> Leased(TDb db, List<TRow> rows)
    {
        var ids = rows.Select(row => row.Id).ToArray();
        var tokens = rows.Select(row => row.LeaseToken).Distinct().ToArray();
        return db.Set<TRow>().Where(row => ids.Contains(row.Id) && row.LeaseToken != null && tokens.Contains(row.LeaseToken));
    }

    /// <summary>What the key of a row is locked in, if work with the same key must not overlap. Null if this row has none, or if that does not matter.</summary>
    private string? LockScope(TDb db, TRow row)
    {
        // The name of a job can have any length. One that is too long is only not found when rows are claimed.
        var keys = Keys(db);
        return row.Key is null || keys.Locked?.Contains(row.Name) == false ? null : keys.Scope ?? JobKey.Of(row.Name);
    }

    /// <summary>Without those that come after other open work with the same key that has already started or is due.</summary>
    /// <param name="alone">
    /// Whether that also goes for earlier work that would be claimed together with them and run before them. A worker that runs one after
    /// another takes both.
    /// </param>
    private IQueryable<TRow> InTurn(TDb db, IQueryable<TRow> rows, DateTimeOffset now, bool alone)
    {
        // What is null is not in the SQL at all, so events are only compared by their key.
        var (_, _, ordered, batched) = Keys(db);
        var all = db.Set<TRow>();
        return ordered is [] ? rows : rows.Where(row => row.Key == null || (ordered != null && !ordered.Contains(row.Name)) || !all.Any(other =>
            (ordered == null || other.Name == row.Name) && other.Key == row.Key && other.DoneAt == null && other.DeadAt == null
            && (other.Attempts > 0 || other.DueAt <= now)
            && (other.CreatedAt < row.CreatedAt || (other.CreatedAt == row.CreatedAt && other.Id.CompareTo(row.Id) < 0))
            && (alone || (batched != null && batched.Contains(row.Name)) || other.DueAt > now || other.LeaseUntil > now
                || other.DueAt > row.DueAt || (other.DueAt == row.DueAt && other.Id.CompareTo(row.Id) > 0))));
    }

    /// <summary>Without those whose key is locked.</summary>
    private IQueryable<TRow> Unlocked(TDb db, IQueryable<TRow> rows, DateTimeOffset now)
    {
        var (scope, locked, _, _) = Keys(db);
        var locks = db.Set<WorkLock>();
        return locked is [] ? rows : rows.Where(row => row.Key == null || (locked != null && !locked.Contains(row.Name)) || !locks.Any(held =>
            held.Scope == (scope ?? row.Name) && held.Key == row.Key && held.LeaseUntil > now));
    }

    /// <summary>
    /// Makes sure that nothing else with the same key runs, and that nothing with the same key should run before. Which rows are claimed
    /// already follows from that, but two workers can look at the same moment, and work can be committed late.
    /// </summary>
    /// <returns>Null if the row has to wait.</returns>
    private async Task<WorkLock?> TakeTurn(TDb db, TRow row, string scope, TimeSpan length, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        if (await _locks.Take(db, scope, row.Key!, now, length, cancellationToken) is not { } turn)
        {
            return null;
        }

        try
        {
            if (await InTurn(db, Leased(db, row), now, alone: true).AnyAsync(cancellationToken))
            {
                return turn;
            }
        }
        catch
        {
            await _locks.End(db, turn);
            throw;
        }

        await _locks.End(db, turn);
        return null;
    }

    async Task<QueueStatus> IQueueControl.GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken)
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

    /// <summary>Events share no queue with jobs, so they have settings of their own.</summary>
    private static QueueSettings Settings(WorkerOptions options, string? queue) => typeof(TRow) == typeof(OutboxRow) ? options.ForEvents() : options.For(queue);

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
        return Waits is { } until && (next < until || (next is null && await open.AnyAsync(cancellationToken))) ? until : next;
    }

    async Task IQueueControl.Clear(CancellationToken cancellationToken)
    {
        _permits.Reset();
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

        // One host at a time. A database deletes rows in any order, so two that delete the same ones could each wait for the other.
        if (await _locks.Take(db, Cleaning, TableName(db), now, CleaningInterval, cancellationToken) is not { } turn)
        {
            _nextCleaning = now + CleaningInterval;
            return;
        }

        try
        {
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
        finally
        {
            await _locks.End(db, turn, isKept: true);
        }
    }

    /// <summary>
    /// Counts the attempt and starts a new lease, so that each item gets a whole one however long those before it took.
    /// False if another worker has taken over in the meantime.
    /// </summary>
    private async Task<bool> Start(TDb db, TRow row, TimeSpan length, CancellationToken cancellationToken)
    {
        DateTimeOffset? until = Clock.GetUtcNow() + length;
        row.Attempts++;
        return await Leased(db, row).ExecuteUpdateAsync(
            set => set.SetProperty(r => r.LeaseUntil, until).SetProperty(r => r.Attempts, row.Attempts),
            cancellationToken) == 1;
    }

    /// <summary>The same for a batch. Returns those that no other worker has taken over.</summary>
    private async Task<List<TRow>> Start(TDb db, List<TRow> rows, TimeSpan length, CancellationToken cancellationToken)
    {
        DateTimeOffset? until = Clock.GetUtcNow() + length;
        var started = await Leased(db, rows).ExecuteUpdateAsync(
            set => set.SetProperty(row => row.LeaseUntil, until).SetProperty(row => row.Attempts, 1), cancellationToken);
        rows.ForEach(row => row.Attempts = 1);
        if (started == rows.Count)
        {
            return rows;
        }

        var ours = await Leased(db, rows).Select(row => row.Id).ToListAsync(cancellationToken);
        return rows.FindAll(row => ours.Contains(row.Id));
    }

    /// <summary>
    /// A shutdown is not the fault of the work it interrupts: the attempt does not count, and it does not have to wait for the
    /// lease to expire. Not cancelled itself, because the shutdown has already begun.
    /// </summary>
    private static async Task GiveBack(TDb db, TRow row, int attempts)
    {
        var mine = Leased(db, row);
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
    private async Task<Delivery> TryRun(
        TRow row, Func<CancellationToken, Task<Delivery>> run, TimeSpan length, CancellationToken lease, bool hasSecret, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease, cancellationToken);
        await using var warning = lease.Register(() => logger.LogWarning(
            "{Queue} {Id} ({Name}) is asked to stop, because its lease of {Lease} is over.", typeof(TRow).Name, row.Id, row.Name, length));
        try
        {
            return await run(stop.Token);
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var problem = $"Did not finish within its lease of {length}.";
            return new Delivery.Retry(problem) { Cause = new("timed_out", problem) };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "{Queue} {Id} failed on attempt {Attempt}.", typeof(TRow).Name, row.Id, row.Attempts);
            return FailureRuntime.React(exception, hasSecret);
        }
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
            var problem = row.Secret is null ? $"{exception.GetType().Name}: {exception.Message}" : exception.GetType().Name;
            return new Delivery.Retry($"{dead.Reason} That could not be recorded yet. {problem}") { Cause = last.Cause, Pause = last.Pause };
        }
    }

    /// <summary>
    /// Claims rows, each for itself or for a batch. Those that have been tried before are always alone, because one of them can be what
    /// ended its last worker.
    /// </summary>
    private async Task<List<List<TRow>>> Claim(TDb db, int max, CancellationToken cancellationToken)
    {
        var claimed = new List<List<TRow>>();
        if (Waits is not null)
        {
            return claimed;
        }

        foreach (var row in await Lease(db, Mine(db), max, cancellationToken))
        {
            if (claimed.Find(rows => rows.Count < Room(rows[0]) && Fits(row) && rows[0].Name == row.Name) is { } batch)
            {
                batch.Add(row);
            }
            else
            {
                claimed.Add([row]);
            }
        }

        try
        {
            foreach (var batch in claimed.Where(rows => rows.Count < Room(rows[0])))
            {
                var name = batch[0].Name;
                batch.AddRange(await Lease(
                    db, Mine(db).Where(row => row.Name == name && row.Attempts == 0 && row.FailureKind == null), Room(batch[0]) - batch.Count, cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Release(Leased(db, [.. claimed.SelectMany(rows => rows)]));
            throw;
        }

        return claimed;

        int Room(TRow row) => Fits(row) ? BatchOf(db, row) : 1;

        static bool Fits(TRow row) => row is { Attempts: 0, FailureKind: null };
    }

    private async Task<List<TRow>> Lease(TDb db, IQueryable<TRow> rows, int max, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        var available = rows.AsNoTracking().Where(row =>
            row.DoneAt == null && row.DeadAt == null && row.DueAt <= now
            && (row.LeaseUntil == null || row.LeaseUntil <= now));

        // Only here and not in the update, because not every database lets an update look at other rows of its table. Whose turn it is
        // is decided right before the start. The first two columns are always null here, but with them the order is that of the index, so
        // the database need not sort everything that waits.
        var ids = await Unlocked(db, InTurn(db, available, now, alone: _settings.Parallelism > 1), now)
            .OrderBy(row => row.DoneAt).ThenBy(row => row.DeadAt).ThenBy(row => row.DueAt).ThenBy(row => row.Id)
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

    /// <summary>For work that someone has brought back to life by hand. There is nothing left that could be tried.</summary>
    private protected static Delivery WithoutSecret()
    {
        const string problem = "Its [Secret] was removed when it was over. Try it again with a whole payload.";
        return new Delivery.Dead(problem) { Cause = new("secret_removed", problem) };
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
        var isOver = delivery is not Delivery.Retry;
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
        async Task<bool> Write() => await Leased(db, row).ExecuteUpdateAsync(
            set => set
                .SetProperty(r => r.DoneAt, done)
                .SetProperty(r => r.DeadAt, dead)
                .SetProperty(r => r.Secret, r => isOver && r.Secret != null ? Secrets.Removed : r.Secret)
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

                    db.Publish(@event, now.Value, row.TraceParent, WorkContext.Continue(row.Context, row.Id));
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
