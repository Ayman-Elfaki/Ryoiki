using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Testing;

/// <summary>One attempt to deliver an event to all its handlers, or to run a job.</summary>
/// <param name="Module">The module that raised the event or has the job.</param>
/// <param name="Version">The version of the event. Null for a job.</param>
/// <param name="Id">The same for every attempt.</param>
/// <param name="Attempt">Counted from 1.</param>
/// <param name="Payload">The event or the arguments of the job as JSON. Null for a job without any.</param>
public sealed record WorkAttempt(string Module, string Name, int? Version, Guid Id, int Attempt, string? Payload, Delivery Outcome)
{
    public bool IsEvent => Version is not null;

    /// <summary>The handler, if it is one with <see cref="OnAttribute.EveryHost"/>, which has attempts of its own. Null otherwise.</summary>
    public string? Handler { get; init; }

    /// <summary>The event, or the arguments of the job.</summary>
    public T Read<T>() => Payload is not null && JsonSerializer.Deserialize<T>(Payload, StoredJson.Options) is { } value
        ? value
        : throw new ExpectationException($"{Name} has no {typeof(T).Name}.");

    public override string ToString()
    {
        var outcome = Outcome switch
        {
            Delivery.Done { Skipped: { } reason } => $"skipped: {reason}",
            Delivery.Done => "done",
            Delivery.Retry retry => $"failed: {retry.Reason}",
            Delivery.Dead dead => $"dead: {dead.Reason}",
        };
        return $"{(IsEvent ? "Event" : "Job")} {Name} of {Module}{(Handler is null ? "" : $" for {Handler}")}, attempt {Attempt}, {outcome}";
    }
}

/// <summary>What ran while an action was tracked.</summary>
public sealed class TrackedWork
{
    internal TrackedWork(IReadOnlyList<WorkAttempt> attempts) => Attempts = attempts;

    /// <summary>Every attempt, in the order in which they ended.</summary>
    public IReadOnlyList<WorkAttempt> Attempts { get; }

    /// <summary>The last attempt of each event.</summary>
    public IReadOnlyList<WorkAttempt> Events => [.. Last(isEvent: true)];

    /// <summary>The last attempt of each job.</summary>
    public IReadOnlyList<WorkAttempt> Jobs => [.. Last(isEvent: false)];

    /// <summary>Every attempt that failed, also if a later one succeeded.</summary>
    public IReadOnlyList<WorkAttempt> Failures => [.. Attempts.Where(attempt => attempt.Outcome is not Delivery.Done)];

    /// <summary>The events of one type, in the order in which they were first delivered.</summary>
    public IReadOnlyList<TEvent> EventsOf<TEvent>() where TEvent : IEvent
    {
        var declared = typeof(TEvent).GetCustomAttribute<EventAttribute>()
            ?? throw new ArgumentException($"{typeof(TEvent).Name} is not an [Event].");
        return [.. Events.Where(work => work.Name == declared.Name && work.Version == declared.Version).Select(work => work.Read<TEvent>())];
    }

    public override string ToString() => Attempts is [] ? "Nothing ran." : string.Join('\n', Attempts);

    private IEnumerable<WorkAttempt> Last(bool isEvent) =>
        Attempts.Where(attempt => attempt.IsEvent == isEvent && attempt.Handler is null).GroupBy(attempt => attempt.Id).Select(attempts => attempts.Last());
}

/// <summary>Tells a test what an action has set in motion.</summary>
public static class Tracking
{
    /// <summary>
    /// Runs an action and then everything that is due, including what that work causes in turn. What was due before is done first
    /// and does not count. The workers have to be off, as for <see cref="BackgroundWork.RunDueWork"/>.
    /// </summary>
    /// <param name="action">Calls a feature or an endpoint, lets time pass, or whatever else causes work.</param>
    /// <param name="allowFailures">False to fail the test if any attempt fails, even if a later one might succeed.</param>
    public static async Task<TrackedWork> Track(
        this IServiceProvider services, Func<Task> action, bool allowFailures = false, CancellationToken cancellationToken = default)
    {
        var workers = services.GetRequiredService<WorkerOptions>();
        if (workers.Enabled || (workers.EveryHost == true && services.GetServices<HostSubscription>().Any()))
        {
            throw new InvalidOperationException(
                "The workers would run events and jobs that nobody tracks. Turn them off with ConfigureWorkers(w => w.Enabled = false), and do not turn EveryHost on.");
        }

        await services.RunDueWork(cancellationToken);

        // Several jobs of one queue can end at the same time.
        var attempts = new ConcurrentQueue<WorkAttempt>();
        var outer = WorkObserver.Current;
        WorkObserver.Current = work =>
        {
            var (version, payload) = work.Row switch
            {
                OutboxRow raised => ((int?)raised.EventVersion, raised.Payload),
                JobRow job => (null, job.Args),
                _ => (null, null),
            };
            attempts.Enqueue(new(work.Module, work.Row.Name, version, work.Row.Id, work.Attempt, payload, work.Outcome) { Handler = work.Handler });
            outer?.Invoke(work);
        };

        // It need not be reset: what an asynchronous method sets is gone when it ends.
        await action();
        await services.RunDueWork(cancellationToken);

        var work = new TrackedWork([.. attempts]);
        return allowFailures || work.Failures is []
            ? work
            : throw new ExpectationException($"{work.Failures.Count} of {work.Attempts.Count} attempts failed:\n{string.Join('\n', work.Failures)}");
    }
}
