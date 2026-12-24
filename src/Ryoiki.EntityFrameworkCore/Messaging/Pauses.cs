namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// Lets a queue pause when too much of its work fails, for example because another system is down, so that this does not use up
/// the attempts of everything that waits. Each host decides for itself.
/// </summary>
/// <param name="FailureRatio">Which part of the attempts has to fail, more than 0 and at most 1.</param>
/// <param name="Minimum">With fewer attempts than this, nothing can be said yet.</param>
/// <param name="Window">Only attempts that ended within this time count.</param>
/// <param name="Pause">How long nothing new is started. After that it begins to count anew.</param>
public sealed record Breaker(double FailureRatio, int Minimum, TimeSpan Window, TimeSpan Pause)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(FailureRatio);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FailureRatio, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(Minimum, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Window, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Pause, TimeSpan.Zero);
    }
}

/// <summary>Knows until when a queue starts nothing new on this host. Jobs of one queue can end at the same time.</summary>
internal sealed class QueuePause(Breaker? breaker, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly Queue<(DateTimeOffset At, bool Failed)> _ended = new();
    private DateTimeOffset _until;

    /// <summary>When the queue goes on, or null if it is not paused.</summary>
    public DateTimeOffset? Until
    {
        get
        {
            lock (_lock)
            {
                return _until > clock.GetUtcNow() ? _until : null;
            }
        }
    }

    /// <summary>Takes note of how an attempt ended.</summary>
    /// <returns>The end of the pause that this began or prolonged, if it did.</returns>
    public DateTimeOffset? Add(Delivery delivery)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            var pause = delivery.Pause;

            // What still ran when the pause began says nothing about the time after it, and neither does what was not meant to run.
            if (breaker is not null && _until <= now && delivery is not Delivery.Done { IsExpected: true })
            {
                _ended.Enqueue((now, delivery is not Delivery.Done));
                while (_ended.Peek().At < now - breaker.Window)
                {
                    _ended.Dequeue();
                }

                if (_ended.Count >= breaker.Minimum && _ended.Count(attempt => attempt.Failed) >= breaker.FailureRatio * _ended.Count)
                {
                    pause = pause > breaker.Pause ? pause : breaker.Pause;
                }
            }

            if (now + pause is not { } until || until <= _until)
            {
                return null;
            }

            _ended.Clear();
            return _until = until;
        }
    }
}
