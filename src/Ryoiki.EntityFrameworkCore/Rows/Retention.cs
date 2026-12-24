using System.ComponentModel;
using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Deletes the workflows of one kind some time after they have ended. Created by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Retention
{
    private readonly Func<ModuleDbContext, DateTimeOffset, int, CancellationToken, Task<(int, int)>> _delete;

    private Retention(string workflow, Func<ModuleDbContext, DateTimeOffset, int, CancellationToken, Task<(int, int)>> delete) => (Workflow, _delete) = (workflow, delete);

    public string Workflow { get; }

    /// <param name="ended">The states that nothing leads out of.</param>
    public static Retention Of<TRow>(string workflow, TimeSpan keep, params string[] ended) where TRow : class, IEndingWorkflowRow =>
        new(workflow, async (db, now, max, cancellationToken) =>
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
    internal Task<(int Found, int Deleted)> Delete(ModuleDbContext db, DateTimeOffset now, int max, CancellationToken cancellationToken) => _delete(db, now, max, cancellationToken);
}
