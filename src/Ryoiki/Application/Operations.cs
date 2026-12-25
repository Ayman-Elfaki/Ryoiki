using System.Text.Json.Serialization;

namespace Ryoiki;

/// <summary>What work can be.</summary>
public enum WorkType
{
    Event,
    Job,
}

/// <summary>
/// Shows and changes the background work of one module: how full its queues are, what was given up, and its recurring jobs. Every
/// module with a database registers one, with its name as the key. Get all of them as <c>IEnumerable&lt;IOperations&gt;</c>.
/// </summary>
public interface IOperations
{
    string Module { get; }

    /// <summary>Counts the work that is not done, for each queue.</summary>
    /// <param name="overdueAfter">How late work may be before it counts as overdue.</param>
    Task<IReadOnlyList<QueueStatus>> Queues(TimeSpan overdueAfter, CancellationToken cancellationToken = default);

    /// <summary>One page of what was given up, beginning with the last of it.</summary>
    /// <param name="cursor">The <see cref="Page{T}.Next"/> or <see cref="Page{T}.Previous"/> of another page, or null for the first one.</param>
    /// <param name="size">At least one, at most 100.</param>
    /// <param name="withTotal">Whether to count all of it as well.</param>
    Task<Result<Page<DeadItem>>> Dead(
        WorkType type, DeadFilter filter, Cursor? cursor = null, int size = 20, bool withTotal = false, CancellationToken cancellationToken = default);

    /// <summary>What has the same name and failed for the same reason, beginning with the largest group.</summary>
    Task<Result<IReadOnlyList<DeadGroup>>> DeadGroups(WorkType type, DeadFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs what was given up again as if it was new, with all its attempts. Of the handlers of an event only those run that gave it up.
    /// If it is given up again, that raises its <c>GaveUp</c> event again.
    /// </summary>
    /// <param name="filter">Has to say something. To mean everything, set <see cref="DeadFilter.Until"/> to now.</param>
    /// <returns>How much was dead and is tried again.</returns>
    Task<Result<int>> Retry(WorkType type, DeadFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the data of an event or the arguments of a job that was given up, and runs it again. Handlers that have already handled
    /// the event do not learn of the change.
    /// </summary>
    /// <param name="payload">
    /// All of it, as JSON. It is checked more strictly than what was stored: values have to follow their rules, and unknown
    /// properties are refused.
    /// </param>
    Task<Result> Retry(WorkType type, Guid id, string payload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes what was given up for good, without telling anyone. A workflow whose timeout is discarded waits forever for it.
    /// </summary>
    /// <inheritdoc cref="Retry(WorkType, DeadFilter, CancellationToken)" path="/param"/>
    /// <returns>How much was deleted.</returns>
    Task<Result<int>> Discard(WorkType type, DeadFilter filter, CancellationToken cancellationToken = default);

    /// <summary>The recurring jobs.</summary>
    Task<IReadOnlyList<Schedule>> Schedules(CancellationToken cancellationToken = default);

    /// <summary>
    /// Skips every run of a recurring job from now on, on all hosts and also after a restart. A run that has already started goes on.
    /// </summary>
    /// <returns>An error if no recurring job has this name.</returns>
    Task<Result> Pause(string job, CancellationToken cancellationToken = default);

    /// <summary>Goes on with the next run. Those in the meantime are not made up for.</summary>
    /// <inheritdoc cref="Pause" path="/returns"/>
    Task<Result> Resume(string job, CancellationToken cancellationToken = default);

    /// <summary>Runs a recurring job now as well, also if it is paused. That does not move the next run.</summary>
    /// <returns>An error if no recurring job has this name, or if it is already running or about to.</returns>
    Task<Result> Trigger(string job, CancellationToken cancellationToken = default);
}

/// <summary>The state of one queue.</summary>
/// <param name="Queue">The name of its table, followed by its own name if the table holds several, such as <c>jobs.reports</c>.</param>
/// <param name="Waiting">Work that is due, including what is running.</param>
/// <param name="Scheduled">Work for later: timeouts, jobs with a time of their own, and what is tried again.</param>
/// <param name="Dead">Work that was given up.</param>
/// <param name="Overdue">The part of <paramref name="Waiting"/> that should have run by now, for example because no worker is running.</param>
/// <param name="PausedUntil">When this host goes on with the queue. Null if it is not paused.</param>
public sealed record QueueStatus(
    string Module, string Queue, int Waiting, int Scheduled, int Dead, int Overdue, DateTimeOffset? PausedUntil = null);

/// <summary>Which dead work is meant. All that is set has to fit.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeadFilter
{
    /// <summary>The name of the event or job.</summary>
    public string? Name { get; init; }

    /// <summary>Why it failed, as in <see cref="DeadGroup.Kind"/>.</summary>
    public string? Kind { get; init; }

    /// <summary>Given up at this time or later.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Given up before this time.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>Only these. None if the list is empty.</summary>
    public IReadOnlyList<Guid>? Ids { get; init; }
}

/// <summary>One event or job that was given up.</summary>
/// <param name="Version">The version of the event. Null for a job.</param>
/// <param name="Payload">The data of the event or the arguments of the job, as JSON. Null for a job without any.</param>
/// <param name="Kind">See <see cref="DeadGroup.Kind"/>.</param>
/// <param name="TraceId">The trace of what caused it.</param>
public sealed record DeadItem(
    Guid Id, string Name, int? Version, string? Payload, string Failure, string Kind, int Attempts, DateTimeOffset CreatedAt,
    DateTimeOffset DeadAt, string? TraceId)
{
    /// <summary>
    /// Whether <see cref="Payload"/> lacks what is marked with <see cref="SecretAttribute"/>. That is gone, so this can only be tried again
    /// with a whole payload.
    /// </summary>
    public bool LacksSecret { get; init; }
}

/// <summary>Dead work with the same name and the same cause.</summary>
/// <param name="Kind">The code of the error, or the exception and the method it came from. <c>gave_up</c> if neither is known.</param>
/// <param name="First">When the first of it was given up.</param>
/// <param name="Last">When the last of it was given up.</param>
public sealed record DeadGroup(string Name, string Kind, int Count, DateTimeOffset First, DateTimeOffset Last);

/// <summary>When a recurring job runs.</summary>
/// <param name="TimeZone">The one that <paramref name="Cron"/> is in. Null if it has none.</param>
/// <param name="Next">Its next time. Null while it is paused.</param>
/// <param name="LastDone">When it last succeeded, unless that has been deleted since. See <c>WorkerOptions.KeepDone</c>.</param>
public sealed record Schedule(
    string Job, string? Cron, string? TimeZone, TimeSpan? Every, DateTimeOffset? Next, DateTimeOffset? LastDone, DateTimeOffset? PausedAt);
