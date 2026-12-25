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
        if (options.Enabled && pump is IQueueControl { IsParallel: true } queue)
        {
            await queue.Serve(stoppingToken);
            return;
        }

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

/// <summary>Runs the jobs of one queue beside all other work.</summary>
internal sealed class QueueWorker<TDb>(JobRunner<TDb> runner, WorkerOptions options) : BackgroundService
    where TDb : ModuleDbContext
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => options.Enabled ? runner.Serve(stoppingToken) : Task.CompletedTask;
}

/// <summary>Options for a queue that no job is in, for example because of a typing error, would do nothing without a word.</summary>
internal sealed class QueueNames(WorkerOptions options, IEnumerable<JobDefinition> jobs, ILogger<QueueNames> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var queue in options.Queues.Except(jobs.Select(job => job.Queue ?? "")))
        {
            logger.LogWarning("ConfigureWorkers sets options for the queue {Queue}, but no job is in it.", queue);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Reads how full the queues are for whoever collects metrics. A gauge that asks by itself could not wait for the database.
/// </summary>
internal sealed class QueueGauges(IEnumerable<IOperations> modules, WorkerOptions options, TimeProvider clock, ILogger<QueueGauges> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (options.Enabled && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var module in Telemetry.CountsQueues ? modules : [])
                {
                    foreach (var status in await module.Queues(TimeSpan.Zero, stoppingToken))
                    {
                        Telemetry.Count(status);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The queues could not be counted.");
            }

            await Task.Delay(Interval, clock, stoppingToken);
        }
    }
}
