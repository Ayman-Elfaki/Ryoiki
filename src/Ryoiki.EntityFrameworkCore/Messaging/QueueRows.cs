namespace Ryoiki.EntityFrameworkCore;

/// <summary>Work claimed by one worker at a time through a lease that expires if the worker dies.</summary>
public abstract class QueueRow
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    /// <summary>The W3C trace that caused this work, so that it shows up in the same trace.</summary>
    public string? TraceParent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset DueAt { get; set; }

    public int Attempts { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset? LeaseUntil { get; set; }

    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>Set when the work was given up. <see cref="Failure"/> says why.</summary>
    public DateTimeOffset? DeadAt { get; set; }

    public string? Failure { get; set; }
}

/// <summary>An event committed together with the change that raised it.</summary>
public sealed class OutboxRow : QueueRow
{
    public int EventVersion { get; set; }

    public required string Payload { get; set; }
}

/// <summary>One run of a job.</summary>
public sealed class JobRow : QueueRow
{
    public string? Args { get; set; }
}

/// <summary>Proof that a handler already processed an event, committed together with its changes.</summary>
public sealed class InboxRow
{
    public Guid EventId { get; set; }

    public required string Handler { get; set; }

    public DateTimeOffset HandledAt { get; set; }
}
