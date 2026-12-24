using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Cronos;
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
    private readonly ConcurrentDictionary<string, CronExpression?> _crons = new();

    protected override async Task<Delivery> Run(JobRow row, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        if (Definition(scope.ServiceProvider.GetRequiredService<TDb>(), row) is not { } definition)
        {
            // Not dead at once: while a new version is rolled out, an old host also gets the jobs that only the new one knows.
            return new Delivery.Retry($"No job is named {row.Name}.");
        }

        try
        {
            return FailureRuntime.React(await definition.Run(scope.ServiceProvider, row.Args, cancellationToken), definition.OnError, Rules);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "The job {Job} {Id} failed on attempt {Attempt}.", row.Name, row.Id, row.Attempts);
            return FailureRuntime.React(exception, definition.OnError, Rules);
        }
    }

    private protected override IEvent? GaveUp(TDb db, JobRow row, Failure failure)
    {
        try
        {
            return Definition(db, row)?.GaveUp?.Invoke(row.Args, failure);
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

    protected override async Task Prepare(TDb db, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        foreach (var job in definitions.Where(job => job.Module == db.Module && job.Queue == Queue))
        {
            if (Next(job, now) is not { } occurrence || _queued.GetValueOrDefault(job.Name) == occurrence)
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
                db.Set<JobRow>().Add(new JobRow { Id = id, Name = job.Name, CreatedAt = now, DueAt = occurrence });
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
        if (definitions.Any(job => job.Module == db.Module && job.Name == row.Name && (job.Cron is not null || job.Every is not null)))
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
    }

    private DateTimeOffset? Next(JobDefinition job, DateTimeOffset now) => job switch
    {
        { Cron: { } cron } => _crons.GetOrAdd(job.Name, _ => Parse(job.Name, cron))?.GetNextOccurrence(now, TimeZoneInfo.Utc),
        { Every: { Ticks: > 0 } every } =>
            new DateTimeOffset((now.UtcTicks / every.Ticks + 1) * every.Ticks, TimeSpan.Zero),
        _ => null,
    };

    /// <summary>One job that cannot be scheduled must not stop the others, so it is reported once and left out.</summary>
    private CronExpression? Parse(string job, string cron)
    {
        try
        {
            return CronExpression.Parse(cron);
        }
        catch (CronFormatException exception)
        {
            logger.LogError(exception, "The job {Job} never runs, because its cron expression '{Cron}' is invalid.", job, cron);
            return null;
        }
    }

    private static Guid OccurrenceId(string job, DateTimeOffset occurrence) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{job}@{occurrence.UtcTicks}")).AsSpan(0, 16));
}

internal sealed class JobScheduler<TDb>(TDb db, TimeProvider clock) : IJobScheduler where TDb : ModuleDbContext
{
    public void Enqueue(string job, object? args, DateTimeOffset due) => db.Schedule(job, args, due, clock.GetUtcNow());
}
