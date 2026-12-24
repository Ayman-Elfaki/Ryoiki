using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Testing;

/// <summary>Drives outboxes and jobs by hand. Turn the workers off with <c>ConfigureWorkers(w => w.Enabled = false)</c>.</summary>
public static class BackgroundWork
{
    /// <summary>
    /// Runs everything that is due in every module, including what that work causes in turn, and the handlers for every host.
    /// </summary>
    /// <returns>How many events and jobs were processed.</returns>
    public static async Task<int> RunDueWork(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        const int limit = 1000;
        var pumps = services.GetServices<IModulePump>().ToList();
        var listeners = services.GetServices<IHostListener>().ToList();
        var total = 0;
        for (var round = 0; round < limit; round++)
        {
            var settled = 0;
            foreach (var pump in pumps)
            {
                settled += await pump.RunOnce(cancellationToken);
            }

            foreach (var listener in listeners)
            {
                settled += await listener.RunOnce(cancellationToken);
            }

            if (settled == 0)
            {
                return total;
            }

            total += settled;
        }

        throw new ExpectationException($"Background work did not settle after {limit} rounds. Is an event raising itself?");
    }

    /// <summary>
    /// Lets time pass until <paramref name="time"/>. Stops whenever something is due and runs it, so that timeouts, retries and
    /// recurring jobs run at their own time and in their order, and not all at once at the end. A job that recurs often makes this
    /// slow, because each time is a step of its own.
    /// </summary>
    /// <param name="setClock">Sets the clock that the application uses, for example <c>clock.SetUtcNow</c> of a <c>FakeTimeProvider</c>.</param>
    /// <returns>How many events and jobs were processed.</returns>
    public static async Task<int> RunUntil(
        this IServiceProvider services, DateTimeOffset time, Action<DateTimeOffset> setClock, CancellationToken cancellationToken = default)
    {
        var clock = services.GetRequiredService<TimeProvider>();
        ArgumentOutOfRangeException.ThrowIfLessThan(time, clock.GetUtcNow());
        var total = await services.RunDueWork(cancellationToken);
        while (clock.GetUtcNow() < time)
        {
            var next = time;
            foreach (var queue in services.Queues())
            {
                next = await queue.NextDue(cancellationToken) is { } due && due < next ? due : next;
            }

            next = services.GetServices<IHostListener>().Min(listener => listener.NextDue) is { } again && again < next ? again : next;

            setClock(next);
            if (clock.GetUtcNow() < next)
            {
                throw new ExpectationException("setClock did not set the TimeProvider of the application, so no time has passed.");
            }

            total += await services.RunDueWork(cancellationToken);
        }

        return total;
    }

    /// <summary>
    /// Deletes all events and jobs of every module, also those that are done or dead, and the proof of what was handled. Everything
    /// else stays, but the deadlines of workflows are jobs and never come any more. For tests that share a database.
    /// </summary>
    public static async Task ClearWork(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        foreach (var queue in services.Queues())
        {
            await queue.Clear(cancellationToken);
        }

        foreach (var listener in services.GetServices<IHostListener>())
        {
            listener.Clear();
        }
    }

    private static IEnumerable<IQueueControl> Queues(this IServiceProvider services) => services.GetServices<IModulePump>().OfType<IQueueControl>();
}
