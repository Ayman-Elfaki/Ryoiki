using System.Text.Json.Serialization;

namespace Ryoiki;

/// <summary>What work can be.</summary>
public enum WorkType
{
    Event,
    Job,
}

/// <summary>
/// The events or the jobs of one module that were given up, to look at them, to try them again or to forget them. Every module
/// with a database registers one for each. Get all of them as <c>IEnumerable&lt;IDeadWork&gt;</c>.
/// </summary>
public interface IDeadWork
{
    string Module { get; }

    WorkType Type { get; }

    /// <summary>One page of it, beginning with what was given up last.</summary>
    /// <param name="cursor">The <see cref="Page{T}.Next"/> or <see cref="Page{T}.Previous"/> of another page, or null for the first one.</param>
    /// <param name="size">At least one, at most 100.</param>
    /// <param name="withTotal">Whether to count all of it as well.</param>
    Task<Result<Page<DeadItem>>> List(
        DeadFilter filter, Cursor? cursor = null, int size = 20, bool withTotal = false, CancellationToken cancellationToken = default);

    /// <summary>What has the same name and failed for the same reason, beginning with the largest group.</summary>
    Task<Result<IReadOnlyList<DeadGroup>>> Groups(DeadFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs it again as if it was new, with all its attempts. Of the handlers of an event only those run that gave it up. If it is
    /// given up again, that raises its <c>GaveUp</c> event again.
    /// </summary>
    /// <param name="filter">Has to say something. To mean everything, set <see cref="DeadFilter.Until"/> to now.</param>
    /// <returns>How much was dead and is tried again.</returns>
    Task<Result<int>> Retry(DeadFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the data of an event or the arguments of a job, and runs it again. Handlers that have already handled the event do
    /// not learn of the change.
    /// </summary>
    /// <param name="payload">
    /// All of it, as JSON. It is checked more strictly than what was stored: values have to follow their rules, and unknown
    /// properties are refused.
    /// </param>
    Task<Result> Retry(Guid id, string payload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes it for good, without telling anyone. A workflow whose timeout is discarded waits forever for it.
    /// </summary>
    /// <inheritdoc cref="Retry(DeadFilter, CancellationToken)" path="/param"/>
    /// <returns>How much was deleted.</returns>
    Task<Result<int>> Discard(DeadFilter filter, CancellationToken cancellationToken = default);
}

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
