namespace Ryoiki;

/// <summary>A queue that can be drained step by step.</summary>
public interface IModulePump
{
    /// <summary>Processes one batch of due work and returns how many items it settled.</summary>
    Task<int> RunOnce(CancellationToken cancellationToken);

    /// <summary>Counts the work that is not done.</summary>
    Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken);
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
