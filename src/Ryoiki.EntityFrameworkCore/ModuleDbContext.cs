using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// The database of one module. Declare a <c>partial</c> class deriving from it; the generator adds the schema, the
/// mapping and a <c>Reads</c> class for queries.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options), IUnitOfWork
{
    private int _queued;

    /// <summary>The module's name, also its database schema.</summary>
    protected internal abstract string Module { get; }

    /// <summary>What happened to child entities since the last commit.</summary>
    internal ChildRows Children => field ??= new ChildRows(this);

    protected abstract void ConfigureRows(ModelBuilder builder);

    async Task<Result> IUnitOfWork.Commit(CancellationToken cancellationToken)
    {
        try
        {
            Children.Finish();
            await SaveChangesAsync(cancellationToken);
            Children.Clear();
            WorkSignal.For(GetType()).Set();
            return Result.Ok;
        }
        catch (DbUpdateConcurrencyException)
        {
            Discard();
            return new Error.Conflict("Someone else changed this in the meantime.");
        }
        catch (Exception exception) when (Conflicts.Of(exception, Model) is { } conflict)
        {
            Discard();
            return conflict;
        }
        catch (Exception exception) when (IsRolledBack(exception))
        {
            Discard();
            return new Error.Conflict("Someone else is changing this at the same time.");
        }
    }

    public void Discard()
    {
        Children.Clear();

        // At any other time children wait, because they may still move. Now they go with their parent, or the next load would
        // find them as they were.
        var timing = ChangeTracker.CascadeDeleteTiming;
        ChangeTracker.CascadeDeleteTiming = CascadeTiming.Immediate;
        foreach (var entry in ChangeTracker.Entries().Where(entry => entry.State != EntityState.Unchanged).ToList())
        {
            entry.State = EntityState.Detached;
        }

        ChangeTracker.CascadeDeleteTiming = timing;
    }

    internal void Publish(IEvent @event, DateTimeOffset at) => Set<OutboxRow>().Add(new OutboxRow
    {
        Id = NextId(at),
        Name = @event.EventName,
        EventVersion = @event.EventVersion,
        Payload = JsonSerializer.Serialize(@event, @event.GetType(), StoredJson.Options),
        TraceParent = Telemetry.TraceParent,
        CreatedAt = at,
        DueAt = at,
    });

    internal void Schedule(string job, object? args, DateTimeOffset due, DateTimeOffset at) => Set<JobRow>().Add(new JobRow
    {
        Id = NextId(at),
        Name = job,
        Args = args is null ? null : JsonSerializer.Serialize(args, args.GetType(), StoredJson.Options),
        TraceParent = Telemetry.TraceParent,
        CreatedAt = at,
        DueAt = due,
    });

    /// <summary>
    /// A version 7 GUID that also sorts in the order of this unit of work. Everything one decision raises has the same
    /// time, and the framework's own GUIDs are in random order within a millisecond.
    /// </summary>
    private Guid NextId(DateTimeOffset at)
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.CreateVersion7(at).TryWriteBytes(bytes, bigEndian: true, out _);

        // 26 bits of sequence right behind the time, around the version and variant bits. 48 random bits remain.
        var sequence = _queued++;
        bytes[6] = (byte)(0x70 | ((sequence >> 22) & 0x0F));
        bytes[7] = (byte)(sequence >> 14);
        bytes[8] = (byte)(0x80 | ((sequence >> 8) & 0x3F));
        bytes[9] = (byte)sequence;
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>23505 is the SQL-standard code for a unique violation.</summary>
    internal static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is DbException { SqlState: "23505" };

    /// <summary>
    /// Class 40 of the SQL-standard codes: a deadlock or a failed serialization. Providers wrap it in exceptions of their
    /// own, so it can be anywhere in the chain.
    /// </summary>
    private static bool IsRolledBack(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbException { SqlState: ['4', '0', ..] })
            {
                return true;
            }
        }

        return false;
    }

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
            Conflicts.Check(entity);
            foreach (var property in entity.GetProperties())
            {
                // A name chosen in OnRowsConfigured stays.
                if (property.FindAnnotation(RelationalAnnotationNames.ColumnName) is null)
                {
                    property.SetColumnName(SnakeCase(property.Name));
                }

                // Someone who chooses the column type also decides what a DateTime in it means.
                if (property.FindAnnotation(RelationalAnnotationNames.ColumnType) is null)
                {
                    StoreInUtc(property);
                }
            }
        }
    }

    /// <summary>A conversion of the application's own stays, unless it is the one of a value object.</summary>
    private static void StoreInUtc(IMutableProperty property)
    {
        var converter = property.GetValueConverter();
        if (converter is null && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTime))
        {
            property.SetValueConverter(new UtcDateTimeConverter());
        }
        else if (converter?.ProviderClrType == typeof(DateTime) && converter.GetType() is { IsGenericType: true } type
            && type.GetGenericTypeDefinition() == typeof(ValueObjectConverter<,>))
        {
            property.SetValueConverter(converter.ComposeWith(new UtcDateTimeConverter()));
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
        row.Property(r => r.TraceParent).HasMaxLength(55);

        // Finished rows are kept, so a search for open ones must be able to step over them.
        row.HasIndex(r => new { r.DoneAt, r.DeadAt, r.DueAt });
    }

    private static string SnakeCase(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))
            ? "_" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));
}
