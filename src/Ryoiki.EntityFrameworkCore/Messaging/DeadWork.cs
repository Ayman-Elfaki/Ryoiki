using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>The part of <see cref="IOperations"/> about the events or the jobs that were given up.</summary>
internal interface IDeadWork
{
    Task<Result<Page<DeadItem>>> List(DeadFilter filter, Cursor? cursor, int size, bool withTotal, CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<DeadGroup>>> Groups(DeadFilter filter, CancellationToken cancellationToken);

    Task<Result<int>> Retry(DeadFilter filter, CancellationToken cancellationToken);

    Task<Result> Retry(Guid id, string payload, CancellationToken cancellationToken);

    Task<Result<int>> Discard(DeadFilter filter, CancellationToken cancellationToken);
}

/// <summary>The dead rows of one table.</summary>
internal abstract class DeadWork<TDb, TRow>(string module, IServiceScopeFactory scopes, TimeProvider clock, ILogger logger) : IDeadWork
    where TDb : ModuleDbContext
    where TRow : QueueRow
{
    private const int MaxSize = 100;

    protected string Module => module;

    public Task<Result<Page<DeadItem>>> List(
        DeadFilter filter, Cursor? cursor, int size, bool withTotal, CancellationToken cancellationToken) => In(async db =>
    {
        if (Check(filter) is { } invalid)
        {
            return invalid;
        }

        var page = await PagingExtensions.PageOf(
            Find(db, filter).AsNoTracking().OrderByDescending(row => row.DeadAt!.Value), cursor, size, row => row, withTotal, MaxSize, cancellationToken);
        return page.Map(rows => new Page<DeadItem>([.. rows.Items.Select(Item)], rows.Next, rows.Previous, rows.Total));
    });

    public Task<Result<IReadOnlyList<DeadGroup>>> Groups(DeadFilter filter, CancellationToken cancellationToken) => In(async db =>
    {
        if (Check(filter) is { } invalid)
        {
            return new Result<IReadOnlyList<DeadGroup>>(invalid);
        }

        var groups = await Find(db, filter)
            .GroupBy(row => new { row.Name, Kind = row.FailureKind ?? Failure.Unknown })
            .Select(rows => new { rows.Key.Name, rows.Key.Kind, Count = rows.Count(), First = rows.Min(row => row.DeadAt), Last = rows.Max(row => row.DeadAt) })
            .OrderByDescending(group => group.Count).ThenBy(group => group.Name).ThenBy(group => group.Kind)
            .ToListAsync(cancellationToken);
        return new Result<IReadOnlyList<DeadGroup>>(
            [.. groups.Select(group => new DeadGroup(group.Name, group.Kind, group.Count, group.First!.Value, group.Last!.Value))]);
    });

    public Task<Result<int>> Retry(DeadFilter filter, CancellationToken cancellationToken) => In<Result<int>>(async db =>
    {
        if ((Check(filter) ?? CheckNotEmpty(filter)) is { } invalid)
        {
            return invalid;
        }

        var count = await Revive(Find(db, filter).Where(row => row.Secret != Secrets.Removed), null, null, cancellationToken);
        var left = await Find(db, filter).CountAsync(row => row.Secret == Secrets.Removed, cancellationToken);
        if (count == 0 && left > 0)
        {
            return new Error.Validation("payload", "What is a [Secret] was removed. Try this again one by one, each with its whole payload.");
        }

        if (left > 0)
        {
            logger.LogWarning("{Count} dead rows of {Queue} in {Module} stay dead, because their secrets were removed.", left, typeof(TRow).Name, Module);
        }

        logger.LogInformation("{Count} dead rows of {Queue} in {Module} are tried again.", count, typeof(TRow).Name, Module);
        return count;
    });

    public Task<Result> Retry(Guid id, string payload, CancellationToken cancellationToken) => In<Result>(async db =>
    {
        var dead = Find(db, new DeadFilter { Ids = [id] });
        if (await dead.AsNoTracking().FirstOrDefaultAsync(cancellationToken) is not { } row)
        {
            return NotFound();
        }

        if (PayloadType(row) is not { } type)
        {
            return new Error.Validation("payload", $"Cannot be changed, because {row.Name} has none, or nothing in this process can read it.");
        }

        var changed = StoredJson.Check(payload, type);
        if (changed.TryGetValue(out Error? invalid))
        {
            return invalid;
        }

        if (Secrets.Of(type).Except(JsonNode.Parse(payload)!.AsObject().Select(property => property.Key)).ToList() is { Count: > 0 } missing)
        {
            return new Error.Validation("payload", $"Lacks {string.Join(" and ", missing)}, which is a [Secret] and was removed.");
        }

        if (await Revive(dead, row, (string)changed.Value, cancellationToken) == 0)
        {
            return NotFound();
        }

        logger.LogInformation("{Queue} {Id} ({Name}) was changed and is tried again.", typeof(TRow).Name, id, row.Name);
        return Result.Ok;

        // Also if someone else was faster and it is not dead any more.
        Error NotFound() => new Error.NotFound($"dead {(typeof(TRow) == typeof(OutboxRow) ? "event" : "job")}");
    });

    public Task<Result<int>> Discard(DeadFilter filter, CancellationToken cancellationToken) => In<Result<int>>(async db =>
    {
        if ((Check(filter) ?? CheckNotEmpty(filter)) is { } invalid)
        {
            return invalid;
        }

        var count = await Find(db, filter).ExecuteDeleteAsync(cancellationToken);
        logger.LogInformation("{Count} dead rows of {Queue} in {Module} are discarded.", count, typeof(TRow).Name, Module);
        return count;
    });

    protected abstract DeadItem Item(TRow row);

    /// <summary>What the payload is read as. Null if there is none, or if nobody here knows.</summary>
    protected abstract Type? PayloadType(TRow row);

    /// <param name="changed">The only row, if there is a new payload.</param>
    /// <param name="payload">The new one, or null to keep the old one.</param>
    protected abstract Task<int> Update(IQueryable<TRow> rows, DateTimeOffset now, TRow? changed, string? payload, CancellationToken cancellationToken);

    /// <summary>A new payload as it is stored, or nothing if there is none.</summary>
    protected (string? Data, string? Secret) Apart(TRow? changed, string? payload) =>
        payload is not null && changed is not null && PayloadType(changed) is { } type ? Secrets.Split(payload, type) : (null, null);

    protected static string? TraceId(TRow row) => row.TraceParent?.Split('-') is [_, var trace, ..] ? trace : null;

    /// <summary>
    /// Without attempts it is new to everyone, also to the handlers that remember to have given it up. See <see cref="IInbox.Find"/>.
    /// </summary>
    private async Task<int> Revive(IQueryable<TRow> dead, TRow? changed, string? payload, CancellationToken cancellationToken)
    {
        var count = await Update(dead, clock.GetUtcNow(), changed, payload, cancellationToken);
        if (count > 0)
        {
            WorkSignal.For(typeof(TDb)).Set();
        }

        return count;
    }

    private static IQueryable<TRow> Find(TDb db, DeadFilter filter)
    {
        var dead = db.Set<TRow>().Where(row => row.DoneAt == null && row.DeadAt != null);
        if (filter.Name is { } name)
        {
            dead = dead.Where(row => row.Name == name);
        }

        if (filter.Kind is { } kind)
        {
            dead = dead.Where(row => (row.FailureKind ?? Failure.Unknown) == kind);
        }

        if (filter.Since is { } since)
        {
            dead = dead.Where(row => row.DeadAt >= since);
        }

        if (filter.Until is { } until)
        {
            dead = dead.Where(row => row.DeadAt < until);
        }

        if (filter.Ids is { } ids)
        {
            dead = dead.Where(row => ids.Contains(row.Id));
        }

        return dead;
    }

    /// <summary>The database would refuse to look for such a text.</summary>
    private static Error? Check(DeadFilter filter) =>
        filter.Name?.Contains('\0') == true ? new Error.Validation("name", ValueRules.NullCharacter)
        : filter.Kind?.Contains('\0') == true ? new Error.Validation("kind", ValueRules.NullCharacter)
        : null;

    /// <summary>Whoever forgets to say what is meant does not mean everything.</summary>
    private static Error? CheckNotEmpty(DeadFilter filter) => filter == new DeadFilter()
        ? new Error.Validation("", "Say which work is meant. For all of it, set until to the current time.")
        : null;

    private async Task<T> In<T>(Func<TDb, Task<T>> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TDb>());
    }
}

internal sealed class DeadEvents<TDb>(
    string module, IServiceScopeFactory scopes, TimeProvider clock, IEnumerable<EventSubscription> subscriptions, ILogger<DeadEvents<TDb>> logger)
    : DeadWork<TDb, OutboxRow>(module, scopes, clock, logger)
    where TDb : ModuleDbContext
{
    protected override DeadItem Item(OutboxRow row) => new(
        row.Id, row.Name, row.EventVersion, row.Payload, row.Failure ?? "", row.FailureKind ?? Failure.Unknown, row.Attempts, row.CreatedAt,
        row.DeadAt!.Value, TraceId(row))
    {
        LacksSecret = row.Secret is Secrets.Removed,
    };

    /// <summary>All handlers read it as the same type, because no two events of a host have the same name and version.</summary>
    protected override Type? PayloadType(OutboxRow row) => subscriptions
        .FirstOrDefault(subscription => subscription.EventName == row.Name && subscription.EventVersion == row.EventVersion)?.EventType;

    protected override Task<int> Update(
        IQueryable<OutboxRow> rows, DateTimeOffset now, OutboxRow? changed, string? payload, CancellationToken cancellationToken)
    {
        // Other data can be about something else.
        var key = payload is not null && changed is not null && PayloadType(changed) is { } type
            ? (JsonSerializer.Deserialize(payload, type, StoredJson.Options) as IEvent)?.EventKey : null;
        var (data, secret) = Apart(changed, payload);
        return rows.ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.Payload, row => data ?? row.Payload)
                .SetProperty(row => row.Secret, row => data == null ? row.Secret : secret)
                .SetProperty(row => row.Key, row => data == null ? row.Key : key)
                .SetProperty(row => row.DeadAt, (DateTimeOffset?)null)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.DueAt, now)
                .SetProperty(row => row.Failure, (string?)null)
                .SetProperty(row => row.FailureKind, (string?)null),
            cancellationToken);
    }
}

internal sealed class DeadJobs<TDb>(
    string module, IServiceScopeFactory scopes, TimeProvider clock, IEnumerable<JobDefinition> definitions, ILogger<DeadJobs<TDb>> logger)
    : DeadWork<TDb, JobRow>(module, scopes, clock, logger)
    where TDb : ModuleDbContext
{
    protected override DeadItem Item(JobRow row) => new(
        row.Id, row.Name, null, row.Args, row.Failure ?? "", row.FailureKind ?? Failure.Unknown, row.Attempts, row.CreatedAt,
        row.DeadAt!.Value, TraceId(row))
    {
        LacksSecret = row.Secret is Secrets.Removed,
    };

    protected override Type? PayloadType(JobRow row) =>
        Definition(row.Name)?.ArgsType;

    /// <remarks>Whoever tries it again wants it to run, however late it is.</remarks>
    protected override Task<int> Update(
        IQueryable<JobRow> rows, DateTimeOffset now, JobRow? changed, string? payload, CancellationToken cancellationToken)
    {
        // Other arguments can be about something else.
        var key = payload is not null && Definition(changed?.Name) is { Key: { } keyOf, ArgsType: { } type }
            ? keyOf(JsonSerializer.Deserialize(payload, type, StoredJson.Options)!) : null;
        var (data, secret) = Apart(changed, payload);
        return rows.ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.Args, row => data ?? row.Args)
                .SetProperty(row => row.Secret, row => data == null ? row.Secret : secret)
                .SetProperty(row => row.Key, row => data == null ? row.Key : key)
                .SetProperty(row => row.ExpiresAt, (DateTimeOffset?)null)
                .SetProperty(row => row.DeadAt, (DateTimeOffset?)null)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.DueAt, now)
                .SetProperty(row => row.Failure, (string?)null)
                .SetProperty(row => row.FailureKind, (string?)null),
            cancellationToken);
    }

    private JobDefinition? Definition(string? name) => definitions.FirstOrDefault(job => job.Module == Module && job.Name == name);
}
