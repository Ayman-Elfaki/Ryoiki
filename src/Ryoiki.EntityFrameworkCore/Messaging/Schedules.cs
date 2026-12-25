using System.Collections.Concurrent;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Knows when the recurring jobs of a module run.</summary>
internal sealed class Timetable(ILogger logger)
{
    private readonly ConcurrentDictionary<string, (CronExpression Cron, TimeZoneInfo Zone)?> _crons = new();

    /// <summary>The first time after this one, or null if there is none.</summary>
    public DateTimeOffset? Next(JobDefinition job, DateTimeOffset now) => job switch
    {
        { Cron: { } cron } => _crons.GetOrAdd(job.Name, _ => Parse(job, cron)) is var (expression, zone) ? expression.GetNextOccurrence(now, zone)?.ToUniversalTime() : null,
        { Every: { Ticks: > 0 } every } =>
            new DateTimeOffset((now.UtcTicks / every.Ticks + 1) * every.Ticks, TimeSpan.Zero),
        _ => null,
    };

    /// <summary>One job that cannot be scheduled must not stop the others, so it is reported once and left out.</summary>
    private (CronExpression, TimeZoneInfo)? Parse(JobDefinition job, string cron)
    {
        try
        {
            return (CronExpression.Parse(cron), job.TimeZone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(job.TimeZone));
        }
        catch (Exception exception) when (exception is CronFormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogError(
                exception, "The job {Job} never runs, because its cron expression '{Cron}' or its time zone '{TimeZone}' is invalid.", job.Name, cron, job.TimeZone);
            return null;
        }
    }
}

/// <summary>
/// Which time zones exist depends on the machine, so the compiler cannot check them. A host that does not know one says so when it
/// starts, and not by leaving out the job.
/// </summary>
internal sealed class TimeZones(WorkerOptions options, IEnumerable<JobDefinition> jobs) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var job in options.Enabled ? jobs.Where(job => job.TimeZone is not null) : [])
        {
            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(job.TimeZone!);
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new InvalidOperationException(
                    $"The job {job.Name} of {job.Module} needs the time zone '{job.TimeZone}', which this machine does not know. It may be misspelled, or the time zone data (tzdata) may not be installed. On Windows a name such as Europe/Berlin also needs InvariantGlobalization to be off.",
                    exception);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The part of <see cref="IOperations"/> about recurring jobs.</summary>
internal sealed class Schedules<TDb>(
    string module, IServiceScopeFactory scopes, TimeProvider clock, IEnumerable<JobDefinition> definitions, ILogger<Schedules<TDb>> logger)
    where TDb : ModuleDbContext
{
    private readonly JobDefinition[] _jobs = [.. definitions.Where(job => job.Module == module && job.IsRecurring).OrderBy(job => job.Name, StringComparer.Ordinal)];
    private readonly Timetable _timetable = new(logger);

    public Task<IReadOnlyList<Schedule>> List(CancellationToken cancellationToken) => In<IReadOnlyList<Schedule>>(async db =>
    {
        var now = clock.GetUtcNow();
        var names = _jobs.Select(job => job.Name).ToArray();
        var paused = await db.Set<WorkSchedule>().AsNoTracking().ToDictionaryAsync(row => row.Name, row => row.PausedAt, cancellationToken);
        var done = await db.Set<JobRow>().Where(row => names.Contains(row.Name) && row.DoneAt != null && row.Failure == null)
            .GroupBy(row => row.Name).Select(rows => new { rows.Key, Last = rows.Max(row => row.DoneAt) })
            .ToDictionaryAsync(rows => rows.Key, rows => rows.Last, cancellationToken);
        return [.. _jobs.Select(job =>
        {
            DateTimeOffset? since = paused.TryGetValue(job.Name, out var at) ? at : null;
            return new Schedule(
                job.Name, job.Cron, job.TimeZone, job.Every, since is null ? _timetable.Next(job, now) : null, done.GetValueOrDefault(job.Name), since);
        })];
    });

    public Task<Result> Pause(string job, CancellationToken cancellationToken) => Change(job, async db =>
    {
        db.Set<WorkSchedule>().Add(new WorkSchedule { Name = job, PausedAt = clock.GetUtcNow() });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("The job {Job} of {Module} is paused.", job, module);
        }
        catch (DbUpdateException exception) when (ModuleDbContext.IsDuplicate(exception))
        {
            // It already was.
        }

        return Result.Ok;
    });

    public Task<Result> Resume(string job, CancellationToken cancellationToken) => Change(job, async db =>
    {
        var pause = db.Set<WorkSchedule>().Where(row => row.Name == job);
        if (await pause.AnyAsync(cancellationToken))
        {
            // Usually a worker has already skipped it. If none was running, it would be late, and nobody waits for it any more.
            var now = clock.GetUtcNow();
            await db.Set<JobRow>().Where(row => row.Name == job && row.Key == null && row.DueAt <= now).Waiting(now)
                .Skip(now, WaitingJobs.Paused, "The job was paused.", cancellationToken);
            await pause.ExecuteDeleteAsync(cancellationToken);
            logger.LogInformation("The job {Job} of {Module} goes on.", job, module);
        }

        return Result.Ok;
    });

    public Task<Result> Trigger(string job, CancellationToken cancellationToken) => Change(job, async db =>
    {
        var now = clock.GetUtcNow();
        if (await db.Set<JobRow>().AnyAsync(
            row => row.Name == job && row.DoneAt == null && row.DeadAt == null && (row.Attempts > 0 || row.DueAt <= now), cancellationToken))
        {
            return new Error.Conflict($"{job} is already running or about to.");
        }

        db.Schedule(job, null, now, now, WaitingJobs.Triggered);
        await db.SaveChangesAsync(cancellationToken);
        WorkSignal.For(typeof(TDb)).Set();
        logger.LogInformation("Someone has asked for a run of the job {Job} of {Module}.", job, module);
        return Result.Ok;
    });

    private async Task<Result> Change(string job, Func<TDb, Task<Result>> change) =>
        _jobs.Any(known => known.Name == job) ? await In(change) : new Error.NotFound("recurring job");

    private async Task<T> In<T>(Func<TDb, Task<T>> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TDb>());
    }
}
