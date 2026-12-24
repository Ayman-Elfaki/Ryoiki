using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// Runs the handlers with <see cref="OnAttribute.EveryHost"/> for the events of one module. Each host reads the outbox for itself and
/// remembers in memory what it has seen. So nobody has to know which hosts there are, and one that is gone leaves nothing behind.
/// </summary>
internal sealed class HostListener<TDb>(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    WorkerOptions options,
    IEnumerable<HostSubscription> subscriptions,
    ILogger<HostListener<TDb>> logger) : BackgroundService, IHostListener
    where TDb : ModuleDbContext
{
    /// <summary>
    /// How far back each look goes behind the one before it, because the clocks of the hosts differ. An event that is not done is found
    /// however old it is, so it does not matter how late it was committed.
    /// </summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(1);

    private readonly QueueSettings _settings = options.ForEvents();
    private readonly Lane[] _lanes = [.. subscriptions.Select(subscription => new Lane(subscription.Handler))];
    private readonly string[] _names = [.. subscriptions.Select(subscription => subscription.Handler.EventName).Distinct()];
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>When it last looked. At first when the host started, so that it misses nothing until the first look.</summary>
    private DateTimeOffset _looked = clock.GetUtcNow();

    /// <summary>What the last look found. What is not found any more cannot come again, unless someone brings it back to life.</summary>
    private HashSet<Guid> _seen = [];

    public DateTimeOffset? NextDue => _lanes.Min(lane => lane.NextDue);

    public void Clear()
    {
        foreach (var lane in _lanes)
        {
            lane.Clear();
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken) => _names is not [] && options.KeepDone < Overlap
        ? throw new InvalidOperationException(
            $"KeepDone is {options.KeepDone}, but {_lanes[0].Handler.Handler} runs on every host, and each of them needs to find its events for at least {Overlap}.")
        : base.StartAsync(cancellationToken);

    public async Task<int> RunOnce(CancellationToken cancellationToken)
    {
        if (_names is [] || options.EveryHost == false)
        {
            return 0;
        }

        await _turn.WaitAsync(cancellationToken);
        try
        {
            await Look(cancellationToken);
            return (await Task.WhenAll(_lanes.Select(lane => Start(lane, cancellationToken)))).Sum();
        }
        finally
        {
            _turn.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_names is [])
        {
            return;
        }

        if (!(options.EveryHost ?? options.Enabled))
        {
            if (options.EveryHost is null)
            {
                logger.LogWarning(
                    "The workers are off, so {Handler} does not run on this host although it is for every host. Set EveryHost in ConfigureWorkers to say whether it should.",
                    _lanes[0].Handler.Handler);
            }

            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before the look, so a commit during it is not missed.
            Task? signal = WorkSignal.For(typeof(TDb)).Next;
            try
            {
                await Look(stoppingToken);

                // Not awaited: a handler that takes long, or never ends, holds up only its own events.
                foreach (var lane in _lanes)
                {
                    _ = Start(lane, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "What {Database} has for every host could not be read and will be tried again.", typeof(TDb).Name);
                signal = null;
            }

            var poll = Task.Delay(options.PollInterval, clock, stoppingToken);
            await Task.WhenAny(signal ?? poll, poll);
        }

        await Task.WhenAll(_lanes.Select(lane => lane.Running));
    }

    /// <summary>
    /// Runs what a handler has to do, beside the other handlers. If it still runs, it takes what is new by itself, or the next look sees
    /// to it.
    /// </summary>
    private Task<int> Start(Lane lane, CancellationToken cancellationToken)
    {
        return lane.Running is { IsCompleted: false } running ? running : lane.Running = Task.Run(Watched, CancellationToken.None);

        async Task<int> Watched()
        {
            try
            {
                return await Run(lane, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // What is left is lost with the memory of this host, which it is about.
                return 0;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "{Handler} was lost sight of on this host.", lane.Handler.Handler);
                return 0;
            }
        }
    }

    private async Task Look(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        DateTimeOffset? since = _looked - Overlap;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();
        var events = db.Set<OutboxRow>().AsNoTracking();

        // One that was done or given up between two looks was not there before, or was committed and done in between. Every part begins
        // with DoneAt, as the index does, because this is asked all the time and finished events are kept.
        var found = await events.Where(row => _names.Contains(row.Name)
                && (row.DoneAt >= since || (row.DoneAt == null && (row.DeadAt == null || row.DeadAt >= since))))
            .Select(row => row.Id).ToListAsync(cancellationToken);

        var fresh = new List<OutboxRow>();
        foreach (var ids in found.Where(id => !_seen.Contains(id)).Chunk(500))
        {
            fresh.AddRange(await events.Where(row => ids.Contains(row.Id)).ToListAsync(cancellationToken));
        }

        // Only now, so that a look that fails is repeated as a whole.
        (_looked, _seen) = (now, [.. found]);
        foreach (var row in fresh.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id))
        {
            var lanes = _lanes.Where(lane => lane.Handler.EventName == row.Name && lane.Handler.EventVersion == row.EventVersion).ToList();
            if (lanes is [])
            {
                logger.LogWarning("On this host only other versions of {Event} than {Version} have handlers for every host.", row.Name, row.EventVersion);
            }

            foreach (var lane in lanes)
            {
                lane.Add(new Pending(db.Module, row, 1, now));
            }
        }
    }

    private async Task<int> Run(Lane lane, CancellationToken cancellationToken)
    {
        var count = 0;
        for (; lane.Take(clock.GetUtcNow()) is { } work; count++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delivery = await Telemetry.Background(
                work.Module, $"{work.Row.Name} on every host", work.Row.TraceParent, () => Handle(lane.Handler, work, cancellationToken));
            var now = clock.GetUtcNow();
            if (delivery.Pause is { } pause)
            {
                lane.Pause(now + pause);
            }

            switch (delivery)
            {
                case Delivery.Retry:
                    lane.Add(work with { Attempt = work.Attempt + 1, Due = now + _settings.Delay(work.Attempt) });
                    break;
                case Delivery.Dead dead:
                    logger.LogError("{Handler} gave up {Event} {Id} on this host: {Reason}", lane.Handler.Handler, work.Row.Name, work.Row.Id, dead.Reason);
                    break;
                case Delivery.Done { Skipped: { } reason }:
                    logger.LogWarning("{Handler} skipped {Event} {Id} on this host: {Reason}", lane.Handler.Handler, work.Row.Name, work.Row.Id, reason);
                    break;
            }

            WorkObserver.Current?.Invoke(new(work.Module, work.Row, work.Attempt, delivery, lane.Handler.Handler));
        }

        return count;
    }

    private async Task<Delivery> Handle(EventSubscription handler, Pending work, CancellationToken cancellationToken)
    {
        var isLast = work.Attempt >= _settings.MaxAttempts;
        var envelope = new EventEnvelope(
            work.Row.Id, work.Row.Name, work.Row.EventVersion, work.Row.Payload, work.Row.CreatedAt, work.Attempt, isLast)
        {
            Context = work.Row.Context,
        };
        using var lease = new CancellationTokenSource(_settings.LeaseDuration, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, cancellationToken);
        await using var warning = lease.Token.Register(() => logger.LogWarning(
            "{Handler} is asked to stop with {Event} {Id} on this host, because its time of {Lease} is over.",
            handler.Handler, work.Row.Name, work.Row.Id, _settings.LeaseDuration));
        try
        {
            return await handler.Handle(scopes, envelope, stop.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var problem = $"Did not finish within {_settings.LeaseDuration}.";
            return isLast ? new Delivery.Dead(problem) : new Delivery.Retry(problem);
        }
    }

    /// <param name="Attempt">The next one, counted from 1.</param>
    private sealed record Pending(string Module, OutboxRow Row, int Attempt, DateTimeOffset Due);

    /// <summary>What one handler still has to do on this host.</summary>
    private sealed class Lane(EventSubscription handler)
    {
        private readonly Lock _lock = new();
        private readonly List<Pending> _pending = [];
        private DateTimeOffset _pausedUntil;

        public EventSubscription Handler => handler;

        /// <summary>The last time it was started, which may not have ended.</summary>
        public Task<int> Running { get; set; } = Task.FromResult(0);

        public DateTimeOffset? NextDue
        {
            get
            {
                lock (_lock)
                {
                    return _pending.Min(work => (DateTimeOffset?)work.Due) is not { } due ? null : due > _pausedUntil ? due : _pausedUntil;
                }
            }
        }

        public void Add(Pending work)
        {
            lock (_lock)
            {
                _pending.Add(work);
            }
        }

        /// <summary>The first that is due, in the order in which they came.</summary>
        public Pending? Take(DateTimeOffset now)
        {
            lock (_lock)
            {
                var index = _pausedUntil > now ? -1 : _pending.FindIndex(work => work.Due <= now);
                if (index < 0)
                {
                    return null;
                }

                var work = _pending[index];
                _pending.RemoveAt(index);
                return work;
            }
        }

        public void Pause(DateTimeOffset until)
        {
            lock (_lock)
            {
                _pausedUntil = until > _pausedUntil ? until : _pausedUntil;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _pending.Clear();
                _pausedUntil = default;
            }
        }
    }
}
