namespace Ryoiki.EntityFrameworkCore;

/// <summary>What workers and tests need to know about a queue, and to do with it.</summary>
internal interface IQueueControl
{
    /// <summary>When the next open work that is not due yet can start.</summary>
    Task<DateTimeOffset?> NextDue(CancellationToken cancellationToken);

    /// <summary>Whether several of its rows may run at the same time.</summary>
    bool IsParallel { get; }

    /// <summary>Works until the host stops.</summary>
    Task Serve(CancellationToken stoppingToken);

    /// <summary>Forgets all work, also what is done.</summary>
    Task Clear(CancellationToken cancellationToken);
}

/// <summary>Tells how each attempt ended.</summary>
internal static class WorkObserver
{
    private static readonly AsyncLocal<Action<string, QueueRow, Delivery>?> _current = new();

    /// <summary>Only sees what runs in the same asynchronous flow, so tests at the same time do not see each other.</summary>
    public static Action<string, QueueRow, Delivery>? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }
}
