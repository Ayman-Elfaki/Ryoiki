using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Counts what starts in a queue with a <see cref="RateLimit"/>, for all hosts together.</summary>
internal sealed class Permits(TimeProvider clock)
{
    private static readonly CompiledQuery<Func<ModuleDbContext, string, CancellationToken, Task<WorkLimit?>>> ByName = new(
        static _ => EF.CompileAsyncQuery((ModuleDbContext db, string name, CancellationToken token) =>
            db.Set<WorkLimit>().AsNoTracking().FirstOrDefault(row => row.Name == name)));

    /// <summary>As ticks, because several jobs can find out at the same time.</summary>
    private long _until;

    /// <summary>When the limit allows more.</summary>
    public DateTimeOffset Until => new(Interlocked.Read(ref _until), TimeSpan.Zero);

    public void Reset() => Interlocked.Exchange(ref _until, 0);

    /// <summary>Asks whether another one may start.</summary>
    /// <returns>When the time began that it counts for, or null if it has to wait.</returns>
    public async Task<DateTimeOffset?> Take(ModuleDbContext db, string name, RateLimit limit, CancellationToken cancellationToken)
    {
        // Each round that does not end here means that someone else was faster.
        while (true)
        {
            var now = clock.GetUtcNow();
            if (await ByName.For(db)(db, name, cancellationToken) is not { } used)
            {
                await db.TryAdd(new WorkLimit { Name = name, Since = now }, cancellationToken);
                continue;
            }

            var current = db.Set<WorkLimit>().Where(row => row.Name == name && row.Since == used.Since);
            if (now >= used.Since + limit.Per)
            {
                await current.ExecuteUpdateAsync(set => set.SetProperty(row => row.Since, now).SetProperty(row => row.Used, 0), cancellationToken);
            }
            else if (used.Used >= limit.Count)
            {
                Interlocked.Exchange(ref _until, (used.Since + limit.Per).UtcTicks);
                return null;
            }
            else if (await current.Where(row => row.Used < limit.Count)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Used, row => row.Used + 1), cancellationToken) == 1)
            {
                return used.Since;
            }
        }
    }

    /// <summary>What did not have to run after all leaves its place to something else.</summary>
    public async Task Return(ModuleDbContext db, string name, DateTimeOffset? permit)
    {
        if (permit is { } since)
        {
            await db.Set<WorkLimit>().Where(row => row.Name == name && row.Since == since && row.Used > 0)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Used, row => row.Used - 1), CancellationToken.None);
        }
    }
}
