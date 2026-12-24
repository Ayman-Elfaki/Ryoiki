using System.Collections.Concurrent;
using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

/// <summary>Jobs in queues of their own.</summary>
public sealed class QueueTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Slow_jobs_hold_up_neither_other_queues_nor_a_free_slot()
    {
        var work = new Holds();
        await using var app = await BoardApp.Start(postgres, hold: new(work.Hold), workers: Two);
        await app.Start();
        await Hold(app, 1, 2, 3);
        await app.Enqueue(jobs => Remind.Enqueue(jobs, new("it"), DateTimeOffset.UtcNow));

        await Eventually(async () => work.Running.Count == 2 && await Done(app, "remind") == 1);

        // The third is not even claimed, so another host could take it.
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'hold' AND lease_token IS NULL AND attempts = 0"));
        var (first, second) = (work.Running.Keys.Min(), work.Running.Keys.Max());
        work.End(first);
        await Eventually(() => Task.FromResult(work.Running.Count == 2 && !work.Running.ContainsKey(first)));
        Assert.Contains(second, work.Running.Keys);

        work.EndAll();
        await Eventually(async () => await Done(app, "hold") == 3);
        Assert.Equal(2, work.Most);
        await app.Stop();
    }

    [Fact]
    public async Task What_comes_later_starts_while_another_one_still_runs()
    {
        var work = new Holds();
        await using var app = await BoardApp.Start(postgres, hold: new(work.Hold), workers: Two);
        await app.Start();
        await Hold(app, 1);
        await Eventually(() => Task.FromResult(work.Running.Count == 1));
        await Hold(app, 2);
        await Eventually(() => Task.FromResult(work.Running.Count == 2));
        work.EndAll();
        await app.Stop();
    }

    [Fact]
    public async Task A_shutdown_gives_back_what_stops_and_records_what_ends()
    {
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        await using var app = await BoardApp.Start(postgres, workers: Two, hold: new(async (number, token) =>
        {
            Interlocked.Increment(ref running);
            await (number == 1 ? Task.Delay(Timeout.Infinite, token) : ending.Task);
        }));
        await app.Start();
        await Hold(app, 1, 2);
        await Eventually(() => Task.FromResult(running == 2));

        var stopped = app.Stop();
        await Eventually(async () => await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE lease_token IS NULL AND attempts = 0") == 1);
        ending.SetResult();
        await stopped;
        Assert.Equal(1, await Done(app, "hold"));
        Assert.Equal(2, running);
    }

    [Fact]
    public async Task A_queue_has_options_of_its_own()
    {
        var most = 0;
        var runs = 0;
        await using var app = await BoardApp.Start(
            postgres,
            hold: new(async (_, token) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref runs));
                await Task.Delay(Timeout.Infinite, token);
            }),
            workers: options => options.Queue("slow", queue =>
            {
                queue.Parallelism = 3;
                queue.MaxAttempts = 1;
                queue.LeaseDuration = TimeSpan.FromMilliseconds(200);
            }));
        await Hold(app, 1, 2, 3);
        await app.Enqueue(jobs => jobs.Enqueue("unknown", null, DateTimeOffset.UtcNow));

        // One round of all queues: these are given up after their only attempt, and the other one waits for its second.
        Assert.Equal(4, await app.RunDueWork());
        Assert.Equal(3, most);
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'hold' AND dead_at IS NOT NULL AND failure LIKE '%00:00:00.2%'"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'unknown' AND dead_at IS NULL AND attempts = 1"));
    }

    [Fact]
    public async Task Each_queue_reports_its_own_health()
    {
        await using var app = await BoardApp.Start(postgres);
        await Hold(app, 1, 2);
        await app.Enqueue(jobs => jobs.Enqueue("unknown", null, DateTimeOffset.UtcNow));
        await app.Scalar<object>("UPDATE boards.jobs SET due_at = due_at - interval '1 hour'");
        await app.Enqueue(jobs => jobs.Enqueue("unknown", null, DateTimeOffset.UtcNow.AddDays(1)));
        await app.Scalar<object>("UPDATE boards.jobs SET dead_at = now() WHERE id = (SELECT id FROM boards.jobs WHERE name = 'hold' LIMIT 1)");

        var report = await app.In(async services =>
        {
            List<QueueStatus> all = [];
            foreach (var pump in services.GetServices<IModulePump>())
            {
                all.Add(await pump.GetStatus(TimeSpan.FromMinutes(5), Token));
            }

            return all;
        });
        Assert.Equal(
            [
                new("boards", "outbox", 0, 0, 0, 0), new("boards", "jobs", 1, 1, 0, 1), new("boards", "jobs.batches", 0, 0, 0, 0),
                new("boards", "jobs.keyed", 0, 0, 0, 0), new("boards", "jobs.slow", 1, 0, 1, 1),
            ], report);
    }

    [Fact]
    public async Task A_recurring_job_is_scheduled_by_its_own_queue_only()
    {
        await using var app = await BoardApp.Start(postgres);
        List<string> ran = [];
        JobDefinition[] jobs = [Every("plain", null), Every("special", "special")];
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(ShopApp.Start);
        var (plain, special) = await app.In(services => Task.FromResult((Runner(services, null), Runner(services, "special"))));

        await special.RunOnce(Token);
        Assert.Equal("special", await app.Scalar<string>("SELECT string_agg(name, ',') FROM boards.jobs"));
        await plain.RunOnce(Token);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await plain.RunOnce(Token));
        Assert.Equal(["plain"], ran);
        Assert.Equal(1, await special.RunOnce(Token));
        Assert.Equal(["plain", "special"], ran);

        JobDefinition Every(string name, string? queue) => new("boards", name, null, TimeSpan.FromHours(1), (_, _, _) =>
        {
            ran.Add(name);
            return Task.FromResult<Delivery>(new Delivery.Done());
        }, queue);

        JobRunner<BoardsDb> Runner(IServiceProvider services, string? queue) => new(
            services.GetRequiredService<IServiceScopeFactory>(), clock, new WorkerOptions(), jobs, NullLogger<JobRunner<BoardsDb>>.Instance, queue);
    }

    private static void Two(WorkerOptions options)
    {
        options.Enabled = true;
        options.PollInterval = TimeSpan.FromMilliseconds(200);
        options.Queue("slow", queue => queue.Parallelism = 2);
    }

    private static Task Hold(BoardApp app, params int[] numbers) => app.Enqueue(jobs =>
    {
        foreach (var number in numbers)
        {
            Boards.Hold.Enqueue(jobs, new(number), DateTimeOffset.UtcNow);
        }
    });

    private static async Task<long> Done(BoardApp app, string job) =>
        await app.Scalar<long>($"SELECT count(*) FROM boards.jobs WHERE name = '{job}' AND done_at IS NOT NULL");

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            await Task.Delay(20, limit.Token);
        }
    }

    /// <summary>Jobs that run until they are told to end.</summary>
    private sealed class Holds
    {
        private int _most;

        public ConcurrentDictionary<int, TaskCompletionSource> Running { get; } = new();

        public int Most => _most;

        private bool _isOver;

        public async Task Hold(int number, CancellationToken cancellationToken)
        {
            var end = Running[number] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _most = Math.Max(_most, Running.Count);
            if (!Volatile.Read(ref _isOver))
            {
                await end.Task.WaitAsync(cancellationToken);
            }

            Running.TryRemove(number, out _);
        }

        public void End(int number) => Running[number].SetResult();

        public void EndAll()
        {
            Volatile.Write(ref _isOver, true);
            foreach (var end in Running.Values)
            {
                end.TrySetResult();
            }
        }
    }
}
