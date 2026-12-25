using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// The database of one module. Declare a <c>partial</c> class deriving from it; the generator adds the schema, the
/// mapping and a <c>Reads</c> class for queries.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options), IUnitOfWork
{
    private const string CommitScope = "commit";

    /// <summary>Much longer than any execution strategy keeps trying.</summary>
    private static readonly TimeSpan CommitExpiry = TimeSpan.FromHours(1);

    /// <summary>What the next commit does to jobs that are already waiting, in this order.</summary>
    private readonly List<JobChange> _changes = [];

    /// <summary>The aggregates that the next commit changes and that cached responses depend on.</summary>
    private readonly HashSet<string> _touched = [];

    private DateTimeOffset _touchedAt;

    private int _queued;

    /// <summary>Whether the next commit has something for the workers. Each time they look costs them several queries.</summary>
    private bool _hasWork;

    /// <summary>The module's name, also its database schema.</summary>
    protected internal abstract string Module { get; }

    /// <summary>What happened to child entities since the last commit.</summary>
    internal ChildRows Children => field ??= new ChildRows(this);

    /// <summary>What a <see cref="CompiledQuery{TQuery}"/> depends on besides the model.</summary>
    internal object QueryOptions => field ??= CompiledQuery.OptionsOf(this);

    protected abstract void ConfigureRows(ModelBuilder builder);

    /// <summary>The workflows that are deleted some time after they have ended.</summary>
    protected internal virtual IReadOnlyList<Retention> Retentions => [];

    /// <summary>The aggregates that the features of the module keep responses about.</summary>
    protected internal virtual IReadOnlyList<CachedAggregate> CachedAggregates => [];

    async Task<Result> IUnitOfWork.Commit(CancellationToken cancellationToken)
    {
        try
        {
            Children.Finish();
            AnnounceTouched();
            await Save(cancellationToken);
            Children.Clear();
            ForgetTouched();
            if (_hasWork)
            {
                _hasWork = false;
                WorkSignal.For(GetType()).Set();
            }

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

    /// <summary>
    /// If the answer to a commit gets lost, an execution strategy that retries saves everything again and runs into what it has
    /// just saved itself. That would look like a conflict with someone else.
    /// </summary>
    private async Task Save(CancellationToken cancellationToken)
    {
        // With entities of the application's own in the model, everything stays as EF Core does it: anyone can change them, even
        // right before they are saved. Only generated code changes rows, so it is known where to look, and once is enough.
        var tracker = ChangeTracker;
        if (!tracker.AutoDetectChangesEnabled || HasOthers(Model))
        {
            await SaveDetected(cancellationToken);
            return;
        }

        Children.DetectChanges();
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            await SaveDetected(cancellationToken);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = true;
        }
    }

    private async Task SaveDetected(CancellationToken cancellationToken)
    {
        // Inside a transaction of the caller nothing is committed yet, and only the caller can try again.
        var strategy = Database.CreateExecutionStrategy();
        if (Database.CurrentTransaction is not null || Database.GetEnlistedTransaction() is not null || Transaction.Current is not null)
        {
            var added = Added();
            await SaveChangesAsync(cancellationToken);
            await ChangeJobs(added);
            _changes.Clear();
            return;
        }

        // Something that nobody else can have saved. An inbox row would not do: another worker may handle the same event.
        var queued = strategy.RetriesOnFailure || _changes.Count > 0 ? ChangeTracker.GetEntriesForState<QueueRow>(added: true).FirstOrDefault()?.Entity : null;
        if (_changes.Count == 0 && (!strategy.RetriesOnFailure || (queued is null && !ChangeTracker.HasChanges())))
        {
            await SaveChangesAsync(cancellationToken);
            return;
        }

        var marker = queued is not null || !strategy.RetriesOnFailure ? null : new WorkKey
        {
            Scope = CommitScope,
            Key = $"{Guid.NewGuid():N}",
            ExpiresAt = DateTimeOffset.UtcNow + CommitExpiry,
        };
        if (marker is not null)
        {
            Set<WorkKey>().Add(marker);
        }

        if (_changes.Count > 0)
        {
            // Accepted at the end, because a second try has to save everything again.
            var added = Added();
            await strategy.ExecuteInTransactionAsync(
                async token =>
                {
                    await SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
                    await ChangeJobs(added);
                },
                _ => IsSaved(),
                cancellationToken);
            ChangeTracker.AcceptAllChanges();
            _changes.Clear();
        }
        else
        {
            try
            {
                await SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                if (!await IsSaved())
                {
                    throw;
                }

                ChangeTracker.AcceptAllChanges();
            }
        }

        if (marker is not null)
        {
            Entry(marker).State = EntityState.Detached;
        }

        Task<bool> IsSaved() => queued switch
        {
            OutboxRow => Set<OutboxRow>().AnyAsync(row => row.Id == queued.Id, cancellationToken),
            JobRow => Set<JobRow>().AnyAsync(row => row.Id == queued.Id, cancellationToken),
            _ => Set<WorkKey>().AnyAsync(row => row.Scope == marker!.Scope && row.Key == marker.Key, cancellationToken),
        };

        Guid[] Added() => _changes.Count == 0 ? [] : [.. AddedJobs().Select(entry => entry.Entity.Id)];

        // After the rest, so that a conflict changes nothing even if the caller goes on with its transaction. What this unit of work
        // queues itself is already as it should be.
        async Task ChangeJobs(Guid[] added)
        {
            // Always in the same order, so that two commits do not wait for each other. Those about the same jobs stay as they came.
            foreach (var change in _changes.OrderBy(change => change.Job, StringComparer.Ordinal).ThenBy(change => change.Key, StringComparer.Ordinal))
            {
                var waiting = Set<JobRow>().Where(row => row.Name == change.Job && row.Key == change.Key && !added.Contains(row.Id)).Waiting(change.At);
                await (change.Due is { } due
                    ? waiting.Move(due, change.ExpiresAt, cancellationToken)
                    : waiting.Skip(change.At, WaitingJobs.Cancelled, "Cancelled.", cancellationToken));
            }
        }
    }

    public void Discard()
    {
        Children.Clear();
        _changes.Clear();
        _touched.Clear();
        _hasWork = false;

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

    public void Reset()
    {
        Children.Clear();
        _changes.Clear();
        _touched.Clear();
        _hasWork = false;
        ChangeTracker.Clear();
    }

    /// <summary>Adds a row at once and forgets it. False if it is there already.</summary>
    internal async Task<bool> TryAdd<T>(T row, CancellationToken cancellationToken) where T : class
    {
        Set<T>().Add(row);
        try
        {
            await SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (IsDuplicate(exception))
        {
            return false;
        }
        finally
        {
            Reset();
        }
    }

    /// <param name="traceParent">The trace that it belongs to, if that is not the current one.</param>
    /// <param name="context">What it takes along, if that is not what this scope knows.</param>
    internal void Publish(IEvent @event, DateTimeOffset at, string? traceParent = null, string? context = null)
    {
        _hasWork = true;
        var (payload, secret) = Secrets.Write(@event);
        Set<OutboxRow>().Add(new OutboxRow
        {
            Id = NextId(at),
            Name = @event.EventName,
            EventVersion = @event.EventVersion,
            Payload = payload,
            Secret = secret,
            TraceParent = traceParent ?? Telemetry.TraceParent,
            CreatedAt = at,
            DueAt = at,
            Key = @event.EventKey,
            Context = context ?? Context,
        });
    }

    /// <summary>Remembers that the next commit changes an aggregate, if a response may be kept that depends on it.</summary>
    internal void Touch(Type aggregate, DateTimeOffset at)
    {
        if (CachedAggregates.FirstOrDefault(cached => cached.Aggregate == aggregate) is { } found)
        {
            (_touchedAt, _hasWork) = (at, true);
            _touched.Add(found.Name);
        }
    }

    /// <summary>
    /// In the outbox, so that every host hears of it if this is committed, and only then. Also this host, because a transaction of the caller
    /// may end long after the commit here.
    /// </summary>
    internal void AnnounceTouched()
    {
        if (_touched.Count > 0)
        {
            Set<OutboxRow>().Add(new OutboxRow
            {
                Id = NextId(_touchedAt),
                Name = CachedResponses.Changed,
                EventVersion = 1,
                Payload = CachedResponses.Write(_touched),
                TraceParent = Telemetry.TraceParent,
                CreatedAt = _touchedAt,
                DueAt = _touchedAt,
            });
        }
    }

    /// <summary>Saved. Whoever has made the change may look at once, so this host does not wait for the event.</summary>
    internal void ForgetTouched()
    {
        if (_touched.Count > 0)
        {
            Services?.GetService<CachedResponses>()?.Raise(_touched);
            _touched.Clear();
        }
    }

    internal void Schedule(string job, object? args, DateTimeOffset due, DateTimeOffset at, string? key = null, DateTimeOffset? expires = null)
    {
        _hasWork = true;
        var (data, secret) = args is null ? (null, null) : Secrets.Write(args);
        Set<JobRow>().Add(new JobRow
        {
            Id = NextId(at),
            Name = job,
            Args = data,
            Secret = secret,
            TraceParent = Telemetry.TraceParent,
            CreatedAt = at,
            DueAt = due,
            Key = key,
            ExpiresAt = expires,
            Context = Context,
        });
    }

    internal void Cancel(string job, string key, DateTimeOffset at)
    {
        foreach (var entry in AddedJobs().Where(entry => entry.Entity.Name == job && entry.Entity.Key == key).ToList())
        {
            entry.State = EntityState.Detached;
        }

        _hasWork = true;
        _changes.Add(new(job, key, at));
    }

    internal void Reschedule(string job, string key, DateTimeOffset due, DateTimeOffset? expires, DateTimeOffset at)
    {
        foreach (var row in AddedJobs().Select(entry => entry.Entity).Where(row => row.Name == job && row.Key == key))
        {
            (row.DueAt, row.ExpiresAt) = (due, expires);
        }

        _hasWork = true;
        _changes.Add(new(job, key, at, due, expires));
    }

    /// <summary>What the scope of this instance knows. Null if it was created without one, for example by a tool.</summary>
    private string? Context => Services?.GetService<WorkContext>()?.Store();

    private IServiceProvider? Services => this.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;

    private IEnumerable<EntityEntry<JobRow>> AddedJobs() => ChangeTracker.GetEntriesForState<JobRow>(added: true);

    /// <summary>Whether the model has entities that are neither generated nor Ryoiki's own.</summary>
    private static bool HasOthers(IModel model) => model.GetOrAddRuntimeAnnotationValue(
        "Ryoiki:HasOthers",
        static model => model!.GetEntityTypes().Any(entity =>
            !entity.ClrType.IsAssignableTo(typeof(IRow)) && entity.ClrType.Assembly != typeof(ModuleDbContext).Assembly),
        model);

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

        // The key of a job belongs to its name, but events with different names can share one.
        builder.Entity<OutboxRow>().HasIndex(row => row.Key);
        builder.Entity<JobRow>().HasIndex(row => new { row.Name, row.Key });
        builder.Entity<InboxRow>(row =>
        {
            row.ToTable("inbox").HasKey(r => new { r.EventId, r.Handler });
            row.Property(r => r.Outcome).HasConversion<string>().HasMaxLength(20);
        });
        ConfigureWork(builder);
        OnRowsConfigured(builder);
        foreach (var cached in CachedAggregates)
        {
            cached.Check(builder.Model);
        }

        foreach (var entity in builder.Model.GetEntityTypes())
        {
            Conflicts.Check(entity);
            ConfigureColumns(entity.GetProperties(), "");
            foreach (var part in entity.ClrType.IsAssignableTo(typeof(IRow)) ? entity.GetComplexProperties() : [])
            {
                ConfigureColumns(part.ComplexType.GetProperties(), SnakeCase(part.Name) + "_");
            }
        }
    }

    private static void ConfigureColumns(IEnumerable<IMutableProperty> properties, string prefix)
    {
        foreach (var property in properties)
        {
            // A name chosen by the application stays.
            if (property.FindAnnotation(RelationalAnnotationNames.ColumnName) is null)
            {
                property.SetColumnName(prefix + SnakeCase(property.Name));
            }

            // Someone who chooses the column type also decides what a DateTime in it means.
            if (property.FindAnnotation(RelationalAnnotationNames.ColumnType) is null)
            {
                StoreInUtc(property);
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

    /// <summary>
    /// Adjusts the generated mapping, for example to add indexes. Every <c>IEntityTypeConfiguration</c> of a generated row was applied before,
    /// so what is said here wins.
    /// </summary>
    protected virtual void OnRowsConfigured(ModelBuilder builder)
    {
    }

    private static void ConfigureQueue<TRow>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TRow> row)
        where TRow : QueueRow
    {
        row.HasKey(r => r.Id);
        row.Property(r => r.Id).ValueGeneratedNever();
        row.Property(r => r.TraceParent).HasMaxLength(55);

        row.Property(r => r.Key).HasMaxLength(WorkKey.MaxLength);

        // Finished rows are kept, so a search for open ones must be able to step over them.
        row.HasIndex(r => new { r.DoneAt, r.DeadAt, r.DueAt });
    }

    private static void ConfigureWork(ModelBuilder builder)
    {
        builder.Entity<WorkKey>(row =>
        {
            row.ToTable("work_keys").HasKey(r => new { r.Scope, r.Key });
            row.Property(r => r.Scope).HasMaxLength(WorkKey.MaxLength);
            row.Property(r => r.Key).HasMaxLength(WorkKey.MaxLength);
            row.HasIndex(r => r.ExpiresAt);
        });
        builder.Entity<WorkLock>(row =>
        {
            row.ToTable("work_locks").HasKey(r => new { r.Scope, r.Key });
            row.Property(r => r.Scope).HasMaxLength(WorkKey.MaxLength);
            row.Property(r => r.Key).HasMaxLength(WorkKey.MaxLength);
        });
        builder.Entity<WorkLimit>().ToTable("work_limits").HasKey(row => row.Name);
        builder.Entity<WorkSchedule>().ToTable("work_schedules").HasKey(row => row.Name);
    }

    private static string SnakeCase(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))
            ? "_" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));

    /// <param name="At">When this was decided.</param>
    /// <param name="Due">Null to cancel them.</param>
    private sealed record JobChange(string Job, string Key, DateTimeOffset At, DateTimeOffset? Due = null, DateTimeOffset? ExpiresAt = null);
}
