using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// The database of one module. Declare a <c>partial</c> class deriving from it; the generator adds the schema, the
/// mapping and a <c>Reads</c> class for queries.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options), IUnitOfWork
{
    /// <summary>The module's name, also its database schema.</summary>
    protected internal abstract string Module { get; }

    protected abstract void ConfigureRows(ModelBuilder builder);

    async Task<Result> IUnitOfWork.Commit(CancellationToken cancellationToken)
    {
        try
        {
            await SaveChangesAsync(cancellationToken);
            WorkSignal.For(GetType()).Set();
            return Result.Ok;
        }
        catch (DbUpdateConcurrencyException)
        {
            Discard();
            return new Error.Conflict("Someone else changed this in the meantime.");
        }
        catch (DbUpdateException exception) when (IsDuplicate(exception))
        {
            Discard();
            return new Error.Conflict("This already exists.");
        }
    }

    public void Discard()
    {
        foreach (var entry in ChangeTracker.Entries().Where(entry => entry.State != EntityState.Unchanged).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    internal void Publish(IEvent @event, DateTimeOffset at) => Set<OutboxRow>().Add(new OutboxRow
    {
        Id = Guid.CreateVersion7(at),
        Name = @event.EventName,
        EventVersion = @event.EventVersion,
        Payload = JsonSerializer.Serialize(@event, @event.GetType()),
        CreatedAt = at,
        DueAt = at,
    });

    internal void Schedule(string job, object? args, DateTimeOffset due, DateTimeOffset at) => Set<JobRow>().Add(new JobRow
    {
        Id = Guid.CreateVersion7(at),
        Name = job,
        Args = args is null ? null : JsonSerializer.Serialize(args, args.GetType()),
        CreatedAt = at,
        DueAt = due,
    });

    /// <summary>23505 is the SQL-standard code for a unique violation.</summary>
    internal static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is DbException { SqlState: "23505" };

    protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
        builder.Properties<DateTimeOffset>().HaveConversion<UtcConverter>();

    protected sealed override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(Module);
        ConfigureRows(builder);
        ConfigureQueue(builder.Entity<OutboxRow>().ToTable("outbox"));
        ConfigureQueue(builder.Entity<JobRow>().ToTable("jobs"));
        builder.Entity<InboxRow>().ToTable("inbox").HasKey(row => new { row.EventId, row.Handler });
        OnRowsConfigured(builder);

        foreach (var entity in builder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(SnakeCase(property.Name));
            }
        }
    }

    /// <summary>Adjusts the generated mapping, for example to add indexes.</summary>
    protected virtual void OnRowsConfigured(ModelBuilder builder)
    {
    }

    private static void ConfigureQueue<TRow>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TRow> row)
        where TRow : QueueRow
    {
        row.HasKey(r => r.Id);
        row.Property(r => r.Id).ValueGeneratedNever();
        row.HasIndex(r => r.DueAt);
    }

    private static string SnakeCase(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))
            ? "_" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));
}
