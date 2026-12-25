using System.ComponentModel;
using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Deletes the workflows of one kind some time after they have ended. Created by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Retention
{
    private readonly Func<ModuleDbContext, DateTimeOffset, int, CancellationToken, Task<(int, int)>> _delete;

    private readonly Type _row;

    private Retention(string workflow, Type row, Func<ModuleDbContext, DateTimeOffset, int, CancellationToken, Task<(int, int)>> delete) =>
        (Workflow, _row, _delete) = (workflow, row, delete);

    public string Workflow { get; }

    /// <param name="ended">The states that nothing leads out of.</param>
    public static Retention Of<TRow>(string workflow, TimeSpan keep, params string[] ended) where TRow : class, IEndingWorkflowRow =>
        new(workflow, typeof(TRow), async (db, now, max, cancellationToken) =>
        {
            // A filter for a branch or tenant is about who may see them, and nobody is asking here.
            var rows = db.Set<TRow>().IgnoreQueryFilters().Where(row => ended.Contains(row.State));

            // They ended before anyone wanted to know when, so their time begins now.
            DateTimeOffset? since = now;
            var found = await rows.Where(row => row.EndedAt == null).OrderBy(row => row.StateVersion).Take(max)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.EndedAt, since), cancellationToken);

            var before = now - keep;
            var deleted = await rows.Where(row => row.EndedAt <= before).OrderBy(row => row.EndedAt).Take(max).ExecuteDeleteAsync(cancellationToken);
            return (found, deleted);
        });

    /// <returns>How many were seen for the first time, and how many were deleted, each at most <paramref name="max"/>.</returns>
    internal Task<(int Found, int Deleted)> Delete(ModuleDbContext db, DateTimeOffset now, int max, CancellationToken cancellationToken)
    {
        if (db.CachedAggregates.FirstOrDefault(cached => cached.Row == _row) is not { } cached)
        {
            return _delete(db, now, max, cancellationToken);
        }

        // Nothing here goes through the store, which would tell the hosts that their cached responses are outdated.
        return db.Database.CreateExecutionStrategy().ExecuteAsync(
            async token =>
            {
                db.Reset();
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                var (found, deleted) = await _delete(db, now, max, token);
                if (found + deleted > 0)
                {
                    db.Touch(cached.Aggregate, now);
                    db.AnnounceTouched();
                    await db.SaveChangesAsync(token);
                }

                await transaction.CommitAsync(token);
                db.ForgetTouched();
                return (found, deleted);
            },
            cancellationToken);
    }
}
