using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Wakes a module's workers right after a commit, so they need not wait for the next poll.</summary>
internal sealed class WorkSignal
{
    private static readonly ConcurrentDictionary<Type, WorkSignal> Signals = new();

    private volatile TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static WorkSignal For(Type db) => Signals.GetOrAdd(db, _ => new WorkSignal());

    public Task Next => _next.Task;

    public void Set() =>
        Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

internal sealed class PumpWorker<TDb, TPump>(
    TPump pump, WorkerOptions options, TimeProvider clock, ILogger<PumpWorker<TDb, TPump>> logger) : BackgroundService
    where TDb : ModuleDbContext
    where TPump : IModulePump
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (options.Enabled && !stoppingToken.IsCancellationRequested)
        {
            // Taken before the run, so a commit during it is not missed.
            Task? signal = WorkSignal.For(typeof(TDb)).Next;
            try
            {
                if (await pump.RunOnce(stoppingToken) > 0)
                {
                    continue;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The {Pump} of {Database} failed and will try again.", typeof(TPump).Name, typeof(TDb).Name);
                signal = null;
            }

            // After a failure only time helps, not more work.
            var poll = Task.Delay(options.PollInterval, clock, stoppingToken);
            await Task.WhenAny(signal ?? poll, poll);
        }
    }
}
