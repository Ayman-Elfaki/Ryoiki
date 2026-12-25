namespace Ryoiki.EntityFrameworkCore;

/// <summary>How background work is polled, leased and retried.</summary>
public sealed class WorkerOptions
{
    /// <summary>Turn off to drive the queues yourself, as tests do.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether the handlers with <see cref="OnAttribute.EveryHost"/> run on this host. The same as <see cref="Enabled"/> if not set. A host
    /// that only answers requests turns the workers off and this on, because it has caches as well.
    /// </summary>
    public bool? EveryHost { get; set; }

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long one event or job may run. Then its <see cref="CancellationToken"/> is cancelled and another worker may start
    /// it again. At most 49 days.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    public int BatchSize { get; set; } = 20;

    public int MaxAttempts { get; set; } = 16;

    /// <summary>
    /// How long to keep finished events and jobs, and the proof that a handler has seen an event. Null keeps them forever.
    /// Must be longer than an event can still be retried, because without that proof its handlers run again.
    /// </summary>
    public TimeSpan? KeepDone { get; set; }

    /// <summary>
    /// How long to keep events and jobs that were given up. Null, the default, keeps them until someone deals with them through
    /// <see cref="IOperations"/>.
    /// </summary>
    public TimeSpan? KeepDead { get; set; }

    /// <summary>The wait after the given failed attempt, counted from 1.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 300));

    /// <summary>
    /// By which part a <see cref="RetryDelay"/> may be longer, at random, so that what failed together is not tried again together.
    /// 0 to wait exactly that long.
    /// </summary>
    public double Jitter { get; set; } = 0.2;

    /// <summary>When a queue pauses because too much fails in it. Never if not set.</summary>
    public Breaker? Breaker { get; set; }

    private readonly QueueOptions _events = new();
    private readonly Dictionary<string, QueueOptions> _queues = [];
    private readonly List<FailureRule> _rules = [];

    internal IReadOnlyList<FailureRule> Rules => _rules;

    internal IReadOnlyCollection<string> Queues => _queues.Keys;

    /// <summary>
    /// Sets how the jobs with this <see cref="JobAttribute.Queue"/> run, in every module that has some. What is not set is the same
    /// as for all other work.
    /// </summary>
    public WorkerOptions Queue(string name, Action<QueueOptions> configure)
    {
        if (!_queues.TryGetValue(name, out var queue))
        {
            _queues[name] = queue = new QueueOptions();
        }

        configure(queue);
        return this;
    }

    /// <summary>
    /// Sets how the events of every module run. With a <see cref="QueueOptions.Parallelism"/> above 1 only those with the same
    /// <see cref="EventAttribute.Key"/> are handled in order.
    /// </summary>
    public WorkerOptions Events(Action<QueueOptions> configure)
    {
        configure(_events);
        return this;
    }

    /// <summary>
    /// Says what to do when an event handler or job throws this or something derived from it. The most specific exception counts, and
    /// an <c>[OnError]</c> on the handler or job comes before this.
    /// </summary>
    /// <param name="pause">How long the queue waits. Only for <see cref="Reaction.Pause"/>, which needs it.</param>
    public WorkerOptions OnError<TException>(Reaction reaction, TimeSpan? pause = null) where TException : Exception =>
        OnError(new FailureRule(reaction, Exception: typeof(TException), Pause: pause));

    /// <summary>The same for an error with this <see cref="Error.Code"/>.</summary>
    /// <inheritdoc cref="OnError{TException}(Reaction, TimeSpan?)"/>
    public WorkerOptions OnError(string code, Reaction reaction, TimeSpan? pause = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return OnError(new FailureRule(reaction, Code: code, Pause: pause));
    }

    private WorkerOptions OnError(FailureRule rule)
    {
        if (rule.Reaction == Reaction.Pause != rule.Pause > TimeSpan.Zero)
        {
            throw new ArgumentException("Reaction.Pause needs to know how long, and no other reaction does.");
        }

        if (_rules.Any(other => other.Exception == rule.Exception && other.Code == rule.Code))
        {
            throw new ArgumentException($"There is already a rule for {rule.Exception?.Name ?? rule.Code}.");
        }

        _rules.Add(rule);
        return this;
    }

    internal QueueSettings For(string? queue) => For(queue is null ? null : _queues.GetValueOrDefault(queue));

    internal QueueSettings ForEvents() => For(_events);

    private QueueSettings For(QueueOptions? own) => new(
        own?.Parallelism ?? 1, own?.LeaseDuration ?? LeaseDuration, own?.MaxAttempts ?? MaxAttempts, own?.RetryDelay ?? RetryDelay,
        Jitter, own?.Breaker ?? Breaker, own?.Limit);

    /// <summary>Some values would stop all work, or give it up without trying, and nothing would say why.</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        foreach (var queue in _queues.Keys.Prepend(null))
        {
            For(queue).Validate();
        }

        ForEvents().Validate();

        if (KeepDone is { } keep)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(keep, TimeSpan.Zero, nameof(KeepDone));
        }

        if (KeepDead is { } keepDead)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(keepDead, TimeSpan.Zero, nameof(KeepDead));
        }
    }
}

/// <summary>How the jobs of one queue run, or all events, where that differs from <see cref="WorkerOptions"/>.</summary>
public sealed class QueueOptions
{
    /// <summary>How many may run at the same time, on each host and in each module. One if not set.</summary>
    public int Parallelism { get; set; } = 1;

    /// <inheritdoc cref="WorkerOptions.LeaseDuration"/>
    public TimeSpan? LeaseDuration { get; set; }

    /// <inheritdoc cref="WorkerOptions.MaxAttempts"/>
    public int? MaxAttempts { get; set; }

    /// <inheritdoc cref="WorkerOptions.RetryDelay"/>
    public Func<int, TimeSpan>? RetryDelay { get; set; }

    /// <inheritdoc cref="WorkerOptions.Breaker"/>
    public Breaker? Breaker { get; set; }

    /// <summary>How many may start within a time, on all hosts together. As many as there are if not set.</summary>
    public RateLimit? Limit { get; set; }
}

/// <summary>
/// How much of a queue may start within a time. All hosts share it, but each module has its own. What has to wait uses up no attempt.
/// </summary>
/// <param name="Count">How many may start. Every attempt counts, and a batch counts once.</param>
/// <param name="Per">
/// How long that lasts. The time begins with the first one that starts, and the next begins after it. So around the end of one up to twice as
/// many can start in a short time.
/// </param>
public sealed record RateLimit(int Count, TimeSpan Per)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Per, TimeSpan.Zero);
    }
}

internal sealed record QueueSettings(
    int Parallelism, TimeSpan LeaseDuration, int MaxAttempts, Func<int, TimeSpan> RetryDelay, double Jitter, Breaker? Breaker, RateLimit? Limit)
{
    public TimeSpan Delay(int attempt) => RetryDelay(attempt) * (1 + (Random.Shared.NextDouble() * Jitter));

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Parallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseDuration, TimeSpan.FromDays(49));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(Jitter);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Jitter, 10);
        Breaker?.Validate();
        Limit?.Validate();
    }
}
