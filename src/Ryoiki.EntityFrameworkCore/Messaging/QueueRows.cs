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

    /// <summary>What went wrong, without what differs each time: the code of the error, or the exception and where it came from.</summary>
    public string? FailureKind { get; set; }

    /// <summary>What this work is about, for work that must not overlap, repeat or run any more.</summary>
    public string? Key { get; set; }

    /// <summary>What the scope that caused this work knew, as JSON.</summary>
    public string? Context { get; set; }

    /// <summary>
    /// What is marked with <see cref="SecretAttribute"/>, as JSON, until the work is over. Then <see cref="Secrets.Removed"/>. Null if
    /// nothing is.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>What the work is about, with its secret as long as that is there. Null for a job without arguments.</summary>
    internal string? Whole => this is { Stored: { } stored } ? Secret is Secrets.Removed ? stored : Secrets.Join(stored, Secret) : null;

    private protected abstract string? Stored { get; }
}

/// <summary>An event committed together with the change that raised it.</summary>
public sealed class OutboxRow : QueueRow
{
    public int EventVersion { get; set; }

    public required string Payload { get; set; }

    private protected override string? Stored => Payload;
}

/// <summary>One run of a job.</summary>
public sealed class JobRow : QueueRow
{
    public string? Args { get; set; }

    private protected override string? Stored => Args;

    /// <summary>When it is too late to start it.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>Proof that a handler is done with an event, committed together with its changes.</summary>
public sealed class InboxRow
{
    public Guid EventId { get; set; }

    public required string Handler { get; set; }

    public DateTimeOffset HandledAt { get; set; }

    /// <summary>How it ended. Null if it was handled.</summary>
    public InboxOutcome? Outcome { get; set; }

    /// <summary>Why it was not handled.</summary>
    public string? Reason { get; set; }

    /// <inheritdoc cref="QueueRow.FailureKind"/>
    public string? FailureKind { get; set; }
}

/// <summary>How a handler can be done with an event that it has not handled.</summary>
public enum InboxOutcome
{
    /// <summary>The event did not matter to it.</summary>
    Skipped,

    /// <summary>It is not tried again, unless the event as a whole is.</summary>
    GaveUp,
}

/// <summary>Something that may be there once, until it expires.</summary>
internal sealed class WorkKey
{
    public const int MaxLength = 200;

    /// <summary>What the key is unique in.</summary>
    public required string Scope { get; set; }

    public required string Key { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Tells whether two uses of the key mean the same.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>What the first use led to.</summary>
    public string? Value { get; set; }
}

/// <summary>Whose turn it is among work with the same key.</summary>
internal sealed class WorkLock
{
    public required string Scope { get; set; }

    public required string Key { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset? LeaseUntil { get; set; }
}

/// <summary>How much of a limit that all hosts share is used up.</summary>
internal sealed class WorkLimit
{
    public required string Name { get; set; }

    /// <summary>When the current window began.</summary>
    public DateTimeOffset Since { get; set; }

    public int Used { get; set; }
}

/// <summary>A recurring job that is paused.</summary>
internal sealed class WorkSchedule
{
    public required string Name { get; set; }

    public DateTimeOffset PausedAt { get; set; }
}
