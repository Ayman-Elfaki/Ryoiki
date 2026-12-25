using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Proves for a while that something has been done. It is saved together with that, so of two at the same time only one can succeed.</summary>
internal sealed class Proof(ModuleDbContext db, string scope, string key, TimeProvider clock)
{
    /// <summary>The proof if there is one, or nothing.</summary>
    public IQueryable<WorkKey> Valid
    {
        get
        {
            var now = clock.GetUtcNow();
            return Rows.Where(row => row.ExpiresAt > now);
        }
    }

    private IQueryable<WorkKey> Rows => db.Set<WorkKey>().Where(row => row.Scope == scope && row.Key == key);

    /// <summary>An expired one would only be cleaned up later, and until then nobody could add another one.</summary>
    public Task RemoveExpired(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return Rows.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Has the next commit save it.</summary>
    public void Add(TimeSpan keepFor, string? fingerprint = null, string? value = null) => db.Set<WorkKey>().Add(
        new WorkKey { Scope = scope, Key = key, ExpiresAt = clock.GetUtcNow() + keepFor, Fingerprint = fingerprint, Value = value });
}
