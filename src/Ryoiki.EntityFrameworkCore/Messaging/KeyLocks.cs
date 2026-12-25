using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>What the keys of a queue mean. Each list has the names of the work that it is about, and is null if it is about all of it.</summary>
/// <param name="Scope">What keys are unique in, or null if that is the name of the work.</param>
/// <param name="Locked">Work that must not overlap if it has the same key.</param>
/// <param name="Ordered">Work that also runs in order then.</param>
/// <param name="Batched">Ordered work of which several run at once, so that none may be claimed together with an earlier one. Null if there is none.</param>
internal sealed record KeyRules(string? Scope, string[]? Locked, string[]? Ordered, string[]? Batched)
{
    public static KeyRules None { get; } = new(null, [], [], null);
}

/// <summary>Locks that all hosts see, and that end by themselves if their host dies.</summary>
internal sealed class KeyLocks(ILogger logger)
{
    private static readonly CompiledQuery<Func<ModuleDbContext, string, string, CancellationToken, Task<WorkLock?>>> ByKey = new(
        static _ => EF.CompileAsyncQuery((ModuleDbContext db, string scope, string key, CancellationToken token) =>
            db.Set<WorkLock>().AsNoTracking().FirstOrDefault(held => held.Scope == scope && held.Key == key)));

    /// <returns>Null if someone else has it.</returns>
    public async Task<WorkLock?> Take(ModuleDbContext db, string scope, string key, DateTimeOffset now, TimeSpan length, CancellationToken cancellationToken)
    {
        // Not the token of a row, because a worker claims several rows with the same one.
        var turn = new WorkLock { Scope = scope, Key = key, LeaseToken = Guid.NewGuid(), LeaseUntil = now + length };
        var locks = db.Set<WorkLock>().Where(other => other.Scope == turn.Scope && other.Key == turn.Key);
        var known = await ByKey.For(db)(db, scope, key, cancellationToken);
        if (known?.LeaseUntil > now)
        {
            return null;
        }

        try
        {
            // One that is over was left behind by a worker that died. Or it is this very one, if the answer to its commit was lost.
            return (known is null && await db.TryAdd(turn, cancellationToken)) || await locks
                .Where(other => other.LeaseUntil == null || other.LeaseUntil <= now || other.LeaseToken == turn.LeaseToken).ExecuteUpdateAsync(
                    set => set.SetProperty(other => other.LeaseToken, turn.LeaseToken).SetProperty(other => other.LeaseUntil, turn.LeaseUntil),
                    cancellationToken) > 0 ? turn : null;
        }
        catch
        {
            await End(db, turn);
            throw;
        }
    }

    /// <param name="isKept">
    /// Whether the row stays, for a lock that is taken again and again. Two that add it at the same moment do no harm, but EF Core logs an
    /// error for one of them.
    /// </param>
    public async Task End(ModuleDbContext db, WorkLock? turn, bool isKept = false)
    {
        try
        {
            if (turn is not null)
            {
                var mine = db.Set<WorkLock>().Where(row => row.Scope == turn.Scope && row.Key == turn.Key && row.LeaseToken == turn.LeaseToken);
                await (isKept
                    ? mine.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null), CancellationToken.None)
                    : mine.ExecuteDeleteAsync(CancellationToken.None));
            }
        }
        catch (Exception exception)
        {
            // The work itself is over, so this is no reason to run it again.
            logger.LogWarning(exception, "Work with the key {Key} waits until {Until}, because its lock could not be removed.", turn!.Key, turn.LeaseUntil);
        }
    }
}
