using System.Collections.Concurrent;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Runs due jobs and queues the next occurrence of recurring ones, for one queue of a module.</summary>
/// <param name="queue">The queue, or null for all jobs that name none. Those that nobody knows belong there as well.</param>
public sealed class JobRunner<TDb>(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    WorkerOptions options,
    IEnumerable<JobDefinition> definitions,
    ILogger<JobRunner<TDb>> logger,
    string? queue = null) : LeasedQueue<TDb, JobRow>(scopes, clock, options, logger, queue)
    where TDb : ModuleDbContext
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _queued = new();
    private readonly Timetable _timetable = new(logger);

    /// <summary>The names of the jobs with a key.</summary>
    private string[]? _keyed;

    /// <summary>Those of them that run in order. Of the others only the last one counts, so it does not wait for those before it.</summary>
    private string[]? _ordered;

    /// <summary>Those of which several run at once.</summary>
    private string[]? _batched;

    protected override async Task<Delivery> Run(JobRow row, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        WorkContext.Restore(scope.ServiceProvider, new WorkInfo($"{db.Module}.{row.Name}", row.Attempts), row.Id, row.Context);
        if (Definition(db, row) is not { } definition)
        {
            // Not dead at once: while a new version is rolled out, an old host also gets the jobs that only the new one knows.
            return new Delivery.Retry($"No job is named {row.Name}.");
        }

        if (await Unwanted(db, definition, row, cancellationToken) is { } reason)
        {
            return reason;
        }

        try
        {
            return Known(FailureRuntime.React(await definition.Run(scope.ServiceProvider, row.Whole, cancellationToken), definition.OnError, Rules));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "The job {Job} {Id} failed on attempt {Attempt}.", row.Name, row.Id, row.Attempts);
            return Known(FailureRuntime.React(exception, definition.OnError, Rules));
        }

        Delivery Known(Delivery delivery) => row.Secret is null ? delivery : FailureRuntime.WithoutMessage(delivery);
    }

    private protected override int BatchOf(TDb db, JobRow row) => Definition(db, row)?.Batch?.Size ?? 1;

    private protected override async Task<(Delivery Batch, IReadOnlyList<Delivery?> Apart)> RunTogether(
        IReadOnlyList<JobRow> rows, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var definition = Definition(db, rows[0])!;
        var apart = new Delivery?[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            apart[i] = await Unwanted(db, definition, rows[i], cancellationToken);
        }

        var together = rows.Where((_, i) => apart[i] is null).ToList();
        if (together is [])
        {
            return (new Delivery.Done(), apart);
        }

        WorkContext.Restore(
            scope.ServiceProvider, new WorkInfo($"{db.Module}.{definition.Name}", 1), together[0].Id, [.. together.Select(row => row.Context)]);

        // No [OnError], because that is about a job that fails and not about one that is in the same batch.
        var delivery = await definition.Batch!.Run(scope.ServiceProvider, [.. together.Select(row => row.Whole)], cancellationToken);
        return (together.TrueForAll(row => row.Secret is null) ? delivery : FailureRuntime.WithoutMessage(delivery), apart);
    }

    /// <summary>Why a job must not run any more although it is due. Null if it may.</summary>
    private async Task<Delivery?> Unwanted(TDb db, JobDefinition definition, JobRow row, CancellationToken cancellationToken)
    {
        if (row.Secret is Secrets.Removed)
        {
            return WithoutSecret();
        }

        var now = Clock.GetUtcNow();
        var same = db.Set<JobRow>().Where(other => other.Name == row.Name && other.Id != row.Id);
        if (definition.IsRecurring)
        {
            if (row.Key != WaitingJobs.Triggered && await db.Set<WorkSchedule>().AnyAsync(paused => paused.Name == row.Name, cancellationToken))
            {
                return WaitingJobs.Unneeded(WaitingJobs.Paused, $"The job is paused. {row.Failure}".TrimEnd());
            }

            // The next run is queued ahead, so it may come while one that someone has asked for is not over yet. Of two of those the
            // first one counts.
            if (await same.Where(other => other.Key == WaitingJobs.Triggered && other.DoneAt == null && other.DeadAt == null
                && (row.Key != WaitingJobs.Triggered || other.CreatedAt < row.CreatedAt
                    || (other.CreatedAt == row.CreatedAt && other.Id.CompareTo(row.Id) < 0))).AnyAsync(cancellationToken))
            {
                return WaitingJobs.Unneeded(WaitingJobs.Overlapping, "Another run is not over yet.");
            }

            // The other one may have started just before this one was saved, and then neither knew of the other. The start of both is
            // saved before they look, so one of them always sees the other.
            if (row.Key == WaitingJobs.Triggered && await same.Where(other =>
                other.DoneAt == null && other.DeadAt == null && other.Attempts > 0 && other.LeaseUntil > now).AnyAsync(cancellationToken))
            {
                return new Delivery.Retry("Another run is not over yet.");
            }
        }

        var replaced = definition.Unique && row.Key is not null ? same.Where(other => other.Key == row.Key) : null;

        // Also if the newer one has already run, because this one is older than that.
        if (replaced is not null && await replaced.AnyAsync(
            other => other.CreatedAt > row.CreatedAt || (other.CreatedAt == row.CreatedAt && other.Id.CompareTo(row.Id) > 0), cancellationToken))
        {
            return WaitingJobs.Unneeded(WaitingJobs.Replaced, "One with the same key was queued later.");
        }

        if (row.ExpiresAt <= now)
        {
            // Whoever wants to know about failures has to hear of this one. The first attempt has already been counted.
            var reason = $"It was too late to start it after {row.ExpiresAt:u}.";
            return row.Attempts > 1
                ? new Delivery.Dead($"{reason} {row.Failure}".TrimEnd()) { Cause = Cause(row.FailureKind ?? WaitingJobs.Expired, row.Failure ?? reason) }
                : WaitingJobs.Unneeded(WaitingJobs.Expired, reason);
        }

        if (replaced is not null)
        {
            // Now, because later nobody might know any more that there was a newer one.
            await replaced.Waiting(now).Skip(now, WaitingJobs.Replaced, "One with the same key was queued later.", cancellationToken);
        }

        return null;

        static Failure Cause(string kind, string message) =>
            kind.Split(" at ", 2) is [var code, var origin] ? new(code, message) { Origin = origin } : new(kind, message);
    }

    private protected override IEvent? GaveUp(TDb db, JobRow row, Failure failure)
    {
        try
        {
            return Definition(db, row)?.GaveUp?.Invoke(row.Whole, failure);
        }
        catch (Exception exception)
        {
            // It would fail the same way again, for example because the arguments cannot be read.
            logger.LogError(exception, "The job {Job} {Id} was given up, but could not raise an event about it.", row.Name, row.Id);
            return null;
        }
    }

    private JobDefinition? Definition(TDb db, JobRow row) =>
        definitions.FirstOrDefault(job => job.Module == db.Module && job.Name == row.Name);

    /// <summary>The name of a job tells its queue. So what was queued before a job moved to another one goes with it.</summary>
    protected override IQueryable<JobRow> Mine(TDb db)
    {
        var jobs = definitions.Where(job => job.Module == db.Module && job.Queue is not null && (Queue is null || job.Queue == Queue))
            .Select(job => job.Name).ToArray();
        return Queue is not null ? db.Set<JobRow>().Where(row => jobs.Contains(row.Name))
            : jobs.Length > 0 ? db.Set<JobRow>().Where(row => !jobs.Contains(row.Name))
            : db.Set<JobRow>();
    }

    private protected override TimeSpan LeaseOf(TDb db, JobRow row) => Definition(db, row)?.Timeout ?? base.LeaseOf(db, row);

    private protected override string? LockScope(TDb db, JobRow row) => row.Key is not null && Keyed(db).Contains(row.Name) ? Lock(row.Name) : null;

    private protected override IQueryable<JobRow> InTurn(TDb db, IQueryable<JobRow> rows, DateTimeOffset now, bool alone)
    {
        var ordered = _ordered ??= Names(db, job => job.Key is not null && !job.Unique);
        var batched = _batched ??= Names(db, job => job.Batch is not null);
        var jobs = db.Set<JobRow>();
        return ordered is [] ? rows : rows.Where(row => row.Key == null || !ordered.Contains(row.Name) || !jobs.Any(other =>
            other.Name == row.Name && other.Key == row.Key && other.DoneAt == null && other.DeadAt == null
            && (other.Attempts > 0 || other.DueAt <= now)
            && (other.CreatedAt < row.CreatedAt || (other.CreatedAt == row.CreatedAt && other.Id.CompareTo(row.Id) < 0))
            && (alone || batched.Contains(row.Name) || other.DueAt > now || other.LeaseUntil > now
                || other.DueAt > row.DueAt || (other.DueAt == row.DueAt && other.Id.CompareTo(row.Id) > 0))));
    }

    private protected override IQueryable<JobRow> Unlocked(TDb db, IQueryable<JobRow> rows, DateTimeOffset now)
    {
        var keyed = Keyed(db);
        var locks = db.Set<WorkLock>();
        return keyed is [] ? rows : rows.Where(row => row.Key == null || !keyed.Contains(row.Name) || !locks.Any(held =>
            held.Scope == row.Name && held.Key == row.Key && held.LeaseUntil > now));
    }

    private string[] Keyed(TDb db) => _keyed ??= Names(db, job => job.Key is not null);

    private string[] Names(TDb db, Func<JobDefinition, bool> which) =>
        [.. definitions.Where(job => job.Module == db.Module && which(job)).Select(job => job.Name)];

    /// <summary>The name of a job can have any length. One that is too long is only not found when rows are claimed.</summary>
    private static string Lock(string name) => JobKey.Of(name);

    protected override async Task Prepare(TDb db, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        foreach (var job in definitions.Where(job => job.Module == db.Module && job.Queue == Queue))
        {
            if (_timetable.Next(job, now) is not { } occurrence || _queued.GetValueOrDefault(job.Name) == occurrence)
            {
                continue;
            }

            // One run at a time: the next would only fail the same way, or work on the same things as the one that still runs.
            if (await db.Set<JobRow>().AnyAsync(
                row => row.Name == job.Name && row.DoneAt == null && row.DeadAt == null && (row.Attempts > 0 || row.DueAt <= now),
                cancellationToken))
            {
                continue;
            }

            // The ID is derived from the occurrence, so any number of hosts queue it exactly once.
            var id = OccurrenceId(job.Name, occurrence);
            if (!await db.Set<JobRow>().AnyAsync(row => row.Id == id, cancellationToken))
            {
                db.Set<JobRow>().Add(new JobRow
                {
                    Id = id, Name = job.Name, CreatedAt = now, DueAt = occurrence, ExpiresAt = occurrence + job.ExpiresAfter,
                });
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException exception) when (ModuleDbContext.IsDuplicate(exception))
                {
                    db.Discard();
                }
            }

            _queued[job.Name] = occurrence;
        }
    }

    /// <summary>
    /// Of the runs of a recurring job that were given up only the last one says something, and only until a later one
    /// succeeds. Nothing is lost with the others, because they have no arguments.
    /// </summary>
    protected override async Task Ended(TDb db, JobRow row)
    {
        if (definitions.Any(job => job.Module == db.Module && job.Name == row.Name && job.IsRecurring))
        {
            await db.Set<JobRow>().Where(other => other.Name == row.Name && other.Id != row.Id && other.Args == null
                && other.DoneAt == null && other.DeadAt != null && other.CreatedAt <= row.CreatedAt).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private protected override async Task Clear(TDb db, CancellationToken cancellationToken)
    {
        await base.Clear(db, cancellationToken);

        // Otherwise the next run of a recurring job would count as queued, although it is gone.
        _queued.Clear();
        if (Queue is null)
        {
            await db.Set<WorkKey>().ExecuteDeleteAsync(cancellationToken);
            await db.Set<WorkSchedule>().ExecuteDeleteAsync(cancellationToken);
            await db.Set<WorkLock>().ExecuteDeleteAsync(cancellationToken);
            await db.Set<WorkLimit>().ExecuteDeleteAsync(cancellationToken);
        }
    }

    private static Guid OccurrenceId(string job, DateTimeOffset occurrence) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{job}@{occurrence.UtcTicks}")).AsSpan(0, 16));
}

internal sealed class JobScheduler<TDb>(TDb db, TimeProvider clock) : IJobScheduler where TDb : ModuleDbContext
{
    public void Enqueue(string job, object? args, DateTimeOffset due, string? key = null, DateTimeOffset? expires = null) =>
        db.Schedule(job, args, due, clock.GetUtcNow(), key, expires);

    public void Cancel(string job, string key) => db.Cancel(job, key, clock.GetUtcNow());

    public void Reschedule(string job, string key, DateTimeOffset due, DateTimeOffset? expires = null) =>
        db.Reschedule(job, key, due, expires, clock.GetUtcNow());
}

/// <summary>Jobs that do not have to run, and why.</summary>
internal static class WaitingJobs
{
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";
    public const string Overlapping = "overlapping";
    public const string Paused = "paused";
    public const string Repeated = "repeated";
    public const string Replaced = "replaced";

    /// <summary>The key of a run of a recurring job that someone has asked for. Its other runs have none.</summary>
    public const string Triggered = "triggered";

    public static Delivery Unneeded(string kind, string reason) => new Delivery.Done { Skipped = reason, IsExpected = true, Cause = new(kind, reason) };

    /// <summary>
    /// What does not run right now. A worker takes several jobs at once and runs them one after another, so one that has a lease may not
    /// have started yet. The worker asks once more before it starts it.
    /// </summary>
    public static IQueryable<JobRow> Waiting(this IQueryable<JobRow> jobs, DateTimeOffset now) => jobs.Where(row =>
        row.DoneAt == null && row.DeadAt == null && (row.Attempts == 0 || row.LeaseUntil == null || row.LeaseUntil <= now));

    /// <summary>Kept as done, so that one can see what became of them.</summary>
    public static Task<int> Skip(this IQueryable<JobRow> jobs, DateTimeOffset now, string kind, string reason, CancellationToken cancellationToken) =>
        jobs.ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.DoneAt, now)
                .SetProperty(row => row.Failure, reason)
                .SetProperty(row => row.FailureKind, kind)
                .SetProperty(row => row.Secret, row => row.Secret == null ? null : Secrets.Removed)
                .SetProperty(row => row.LeaseToken, (Guid?)null)
                .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
            cancellationToken);

    public static Task<int> Move(this IQueryable<JobRow> jobs, DateTimeOffset due, DateTimeOffset? expires, CancellationToken cancellationToken) =>
        jobs.ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.DueAt, due)
                .SetProperty(row => row.ExpiresAt, expires)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.Failure, (string?)null)
                .SetProperty(row => row.FailureKind, (string?)null)
                .SetProperty(row => row.LeaseToken, (Guid?)null)
                .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null),
            cancellationToken);
}

/// <summary>Remembers which jobs have run. Used by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class JobRuns
{
    /// <summary>Runs a job unless one with the same key succeeded a short time ago, and commits its changes with the proof.</summary>
    /// <param name="wrap">Puts behaviors around the job and the commit. They are not asked about one that does not run.</param>
    public static async Task<Delivery> Once(
        ModuleDbContext db, string job, string key, TimeSpan uniqueFor, TimeProvider clock, Func<Task<Delivery>> run, CancellationToken cancellationToken,
        Func<Next<Delivery>, Next<Delivery>>? wrap = null)
    {
        // The name of a job can have any length.
        var scope = JobKey.Of($"job:{job}");
        var proofs = db.Set<WorkKey>().Where(row => row.Scope == scope && row.Key == key);
        if (await IsKnown())
        {
            return Repeated();
        }

        // It would only be cleaned up later, and until then nobody could add another one.
        var now = clock.GetUtcNow();
        await proofs.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
        return await (wrap is null ? Ran() : wrap(Ran)());

        Task<Delivery> Ran() => WorkRuntime.Run(db, async () =>
        {
            var delivery = await run();
            if (delivery is not Delivery.Done)
            {
                return delivery;
            }

            // Not earlier, because a list of decisions commits several times before the job is done.
            db.Set<WorkKey>().Add(new WorkKey { Scope = scope, Key = key, ExpiresAt = clock.GetUtcNow() + uniqueFor });
            var saved = await ((IUnitOfWork)db).Commit(cancellationToken);

            // Of two at the same time only one can add the proof.
            return !saved.Succeeded && await IsKnown() ? Repeated() : Delivery.From(saved);
        });

        Task<bool> IsKnown()
        {
            var at = clock.GetUtcNow();
            return proofs.AnyAsync(row => row.ExpiresAt > at, cancellationToken);
        }

        // Maybe by this very job, if its worker died before it could say so.
        Delivery Repeated() => WaitingJobs.Unneeded(WaitingJobs.Repeated, $"One with the same key has already run within {uniqueFor}.");
    }
}
