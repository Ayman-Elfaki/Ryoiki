using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Runs due jobs and queues the next occurrence of recurring ones.</summary>
public sealed class JobRunner<TDb>(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    WorkerOptions options,
    IEnumerable<JobDefinition> definitions,
    ILogger<JobRunner<TDb>> logger) : LeasedQueue<TDb, JobRow>(scopes, clock, options, logger)
    where TDb : ModuleDbContext
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _queued = new();

    protected override async Task<Delivery> Run(JobRow row, CancellationToken cancellationToken)
    {
        await using var scope = Scopes.CreateAsyncScope();
        var module = scope.ServiceProvider.GetRequiredService<TDb>().Module;
        return definitions.FirstOrDefault(job => job.Module == module && job.Name == row.Name) is { } definition
            ? await definition.Run(scope.ServiceProvider, row.Args, cancellationToken)
            : new Delivery.Dead($"No job is named {row.Name}.");
    }

    protected override async Task Prepare(TDb db, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        foreach (var job in definitions.Where(job => job.Module == db.Module))
        {
            if (Next(job, now) is not { } occurrence || _queued.GetValueOrDefault(job.Name) == occurrence)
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

    private static DateTimeOffset? Next(JobDefinition job, DateTimeOffset now) => job switch
    {
        { Cron: { } cron } => CronExpression.Parse(cron).GetNextOccurrence(now, TimeZoneInfo.Utc),
        { Every: { Ticks: > 0 } every } =>
            new DateTimeOffset((now.UtcTicks / every.Ticks + 1) * every.Ticks, TimeSpan.Zero),
        _ => null,
    };

    private static Guid OccurrenceId(string job, DateTimeOffset occurrence) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{job}@{occurrence.UtcTicks}")).AsSpan(0, 16));
}

internal sealed class JobScheduler<TDb>(TDb db, TimeProvider clock) : IJobScheduler where TDb : ModuleDbContext
{
    public void Enqueue(string job, object? args, DateTimeOffset due) => db.Schedule(job, args, due, clock.GetUtcNow());
}
