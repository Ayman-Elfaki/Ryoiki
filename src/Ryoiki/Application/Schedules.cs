namespace Ryoiki;

/// <summary>
/// The recurring jobs of one module. Every module with a database registers one. Get all of them as
/// <c>IEnumerable&lt;ISchedules&gt;</c>. All hosts follow it, and it stays that way when they restart.
/// </summary>
public interface ISchedules
{
    string Module { get; }

    Task<IReadOnlyList<Schedule>> List(CancellationToken cancellationToken = default);

    /// <summary>Skips every run of the job from now on. A run that has already started goes on.</summary>
    /// <returns>An error if no recurring job has this name.</returns>
    Task<Result> Pause(string job, CancellationToken cancellationToken = default);

    /// <summary>Goes on with the next run. Those in the meantime are not made up for.</summary>
    /// <inheritdoc cref="Pause" path="/returns"/>
    Task<Result> Resume(string job, CancellationToken cancellationToken = default);

    /// <summary>Runs the job now as well, also if it is paused. That does not move the next run.</summary>
    /// <returns>An error if no recurring job has this name, or if it is already running or about to.</returns>
    Task<Result> Trigger(string job, CancellationToken cancellationToken = default);
}

/// <summary>When a recurring job runs.</summary>
/// <param name="TimeZone">The one that <paramref name="Cron"/> is in. Null if it has none.</param>
/// <param name="Next">Its next time. Null while it is paused.</param>
/// <param name="LastDone">When it last succeeded, unless that has been deleted since. See <c>WorkerOptions.KeepDone</c>.</param>
public sealed record Schedule(
    string Job, string? Cron, string? TimeZone, TimeSpan? Every, DateTimeOffset? Next, DateTimeOffset? LastDone, DateTimeOffset? PausedAt);
