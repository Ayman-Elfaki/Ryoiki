namespace Ryoiki.EntityFrameworkCore;

/// <summary>What workers and tests need to know about a queue, and to do with it.</summary>
internal interface IQueueControl
{
    /// <summary>When the next open work that is not due yet can start.</summary>
    Task<DateTimeOffset?> NextDue(CancellationToken cancellationToken);

    /// <summary>Whether several of its rows may run at the same time.</summary>
    bool IsParallel { get; }

    /// <summary>Counts the work that is not done.</summary>
    Task<QueueStatus> GetStatus(TimeSpan overdueAfter, CancellationToken cancellationToken);

    /// <summary>Works until the host stops.</summary>
    Task Serve(CancellationToken stoppingToken);

    /// <summary>Forgets all work, also what is done.</summary>
    Task Clear(CancellationToken cancellationToken);
}

/// <summary>What tests need to know about the handlers that run on every host.</summary>
internal interface IHostListener
{
    /// <summary>Runs what has come since the last time, and what is to be tried again by now.</summary>
    /// <returns>How often a handler ran.</returns>
    Task<int> RunOnce(CancellationToken cancellationToken);

    /// <summary>When something is tried again.</summary>
    DateTimeOffset? NextDue { get; }

    /// <summary>Forgets what was to be tried again.</summary>
    void Clear();
}

/// <summary>How an attempt ended.</summary>
/// <param name="Handler">The handler, if it runs on every host. Null for what is done once.</param>
internal sealed record ObservedWork(string Module, QueueRow Row, int Attempt, Delivery Outcome, string? Handler = null);

/// <summary>Tells how each attempt ended.</summary>
internal static class WorkObserver
{
    private static readonly AsyncLocal<Action<ObservedWork>?> _current = new();

    /// <summary>Only sees what runs in the same asynchronous flow, so tests at the same time do not see each other.</summary>
    public static Action<ObservedWork>? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }
}
