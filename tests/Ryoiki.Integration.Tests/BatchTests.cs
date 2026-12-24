using System.Collections.Concurrent;
using System.Diagnostics;
using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Jobs that run together, how many may start within a time, and how long one may take.</summary>
public sealed class BatchTests(Postgres postgres)
{
    private readonly FakeTimeProvider _clock = new(ShopApp.Start);

    /// <summary>What ran, a batch as one text.</summary>
    private readonly ConcurrentQueue<string> _ran = new();

    private Func<int[], CancellationToken, Task<Result>> _collect = (_, _) => Task.FromResult(Result.Ok);
    private Func<int, CancellationToken, Task<Result>> _move = (_, _) => Task.FromResult(Result.Ok);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Result No => new DomainError("collect.no", "No.");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_batch_commits_at_once(int parallelism)
    {
        await using var app = await Start(options =>
        {
            options.BatchSize = 3; // A batch may be larger than what a worker takes otherwise.
            options.Queue("batches", queue => queue.Parallelism = parallelism);
        });
        var board = await app.Open("board");
        await Collect(app, [.. Enumerable.Range(1, 5)]);
        Assert.Equal(5, await app.RunDueWork());
        Assert.Equal(["1 2 3 4 5"], await app.Cards(board));

        // Whatever is due, and no more than fits.
        await Collect(app, [.. Enumerable.Range(1, 7)]);
        Assert.Equal(7, await app.RunDueWork());
        Assert.Equal([5, 5, 2], _ran.Select(batch => batch.Split(' ').Length));
        Assert.Equal(["done"], (await Jobs(app)).Select(job => job.Split(' ')[1]).Distinct());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task One_that_fails_does_not_hold_back_the_others(int maxAttempts)
    {
        _collect = (numbers, _) => Task.FromResult(numbers.Contains(3) ? No : Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = maxAttempts);
        var board = await app.Open("board");
        await Collect(app, 1, 2, 3, 4);
        await app.Services.RunUntil(ShopApp.Start.AddMinutes(10), _clock.SetUtcNow, Token);

        Assert.Equal(["1", "2", "4"], await app.Cards(board));
        Assert.Equal(["1 2 3 4", "1", "2", "3", "4", .. Enumerable.Repeat("3", maxAttempts - 1)], _ran);
        Assert.Equal(["1 done 1", "2 done 1", $"3 dead {maxAttempts}", "4 done 1"], await Jobs(app));

        // Only for the one that is to blame, and once.
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE name = 'boards.ping_lost' AND payload::text LIKE '%collect%'"));
    }

    [Fact]
    public async Task One_that_throws_or_cannot_be_read_does_not_hold_back_the_others()
    {
        _collect = (numbers, _) => numbers.Contains(1) ? throw new InvalidOperationException("Broken.") : Task.FromResult(Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = 1);
        await app.Open("board");
        await Collect(app, 1, 2, 3);
        await app.Scalar<object>("UPDATE boards.jobs SET args = '{ \"Title\": 1, \"Number\": 2 }' WHERE args::json->>'Number' = '2'");
        await app.RunDueWork();
        Assert.Equal(["1 dead 1", "2 dead 1", "3 done 1"], await Jobs(app));
        Assert.Equal(["1", "3"], _ran);
    }

    /// <summary>One of them may be what ended the process.</summary>
    [Fact]
    public async Task After_their_worker_died_each_of_a_batch_runs_alone()
    {
        await using var app = await Start();
        await app.Open("board");
        await Collect(app, 1, 2);
        await app.Scalar<object>("UPDATE boards.jobs SET attempts = 1");
        await Collect(app, 3, 4);
        await app.RunDueWork();
        Assert.Equal(["1", "2", "3 4"], _ran.Order(StringComparer.Ordinal));
        Assert.Equal(["1 done 2", "2 done 2", "3 done 1", "4 done 1"], await Jobs(app));
    }

    [Fact]
    public async Task A_batch_that_takes_too_long_is_not_tried_again_as_one()
    {
        _collect = async (numbers, token) =>
        {
            if (numbers.Length > 1)
            {
                _clock.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(Timeout.Infinite, token);
            }

            return Result.Ok;
        };
        await using var app = await Start();
        await app.Open("board");
        await Collect(app, 1, 2);
        await app.RunDueWork();
        Assert.Equal(["1 2", "1", "2"], _ran);
        Assert.Equal(["1 done 1", "2 done 1"], await Jobs(app));
    }

    [Fact]
    public async Task A_shutdown_gives_a_whole_batch_back()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _collect = async (_, token) =>
        {
            await stopping.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return Result.Ok;
        };
        await using var app = await Start();
        await app.Open("board");
        await Collect(app, 1, 2);
        await app.Enqueue(jobs => Sort.Enqueue(jobs, new(1, 3), _clock.GetUtcNow()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Host(app, "batches").RunOnce(stopping.Token));
        Assert.Equal(["1 waiting 0", "2 waiting 0", "3 waiting 0"], await Jobs(app));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE lease_token IS NOT NULL OR lease_until IS NOT NULL"));
    }

    [Fact]
    public async Task What_is_not_needed_any_more_is_left_out_of_a_batch()
    {
        await using var app = await Start();
        await app.Open("board");
        await Collect(app, 1);
        _clock.Advance(TimeSpan.FromHours(1));
        await Collect(app, 2, 3);
        await app.RunDueWork();
        Assert.Equal(["2 3"], _ran);
        Assert.Equal(["1 expired 1", "2 done 1", "3 done 1"], await Jobs(app));

        await Collect(app, 4, 5);
        _clock.Advance(TimeSpan.FromHours(1));
        await app.RunDueWork();
        Assert.Equal(["2 3"], _ran);
    }

    [Fact]
    public async Task A_batch_never_holds_two_about_the_same_thing()
    {
        var fails = true;
        _collect = (numbers, _) => Task.FromResult(fails && numbers is [1] ? No : numbers.Length > 1 && numbers.Contains(1) ? No : Result.Ok);
        await using var app = await Start();
        await app.Enqueue(jobs =>
        {
            foreach (var (thing, number) in new[] { (1, 1), (1, 2), (2, 3), (2, 4), (3, 5) })
            {
                Sort.Enqueue(jobs, new(thing, number), _clock.GetUtcNow());
            }
        });
        await app.RunDueWork();
        Assert.Equal(["1 3 5", "1", "3", "5", "4"], _ran);

        fails = false;
        _clock.Advance(TimeSpan.FromSeconds(3));
        await app.RunDueWork();
        Assert.Equal(["1", "2"], _ran.Skip(5));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.work_locks WHERE scope <> '*cleaning'"));
    }

    [Fact]
    public async Task Tests_replace_each_job_of_a_batch()
    {
        ConcurrentQueue<int> replaced = [];
        await using var app = await Start(replace: services => services.ReplaceJob<Collect.Args>("boards.collect", (args, _) =>
        {
            replaced.Enqueue(args.Number);
            return Task.CompletedTask;
        }));
        await Collect(app, 1, 2);
        await app.RunDueWork();
        Assert.Equal([1, 2], replaced);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Tests_see_each_job_of_a_batch()
    {
        _collect = (numbers, _) => Task.FromResult(numbers.Contains(2) ? No : Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = 1);
        await app.Open("board");
        var tracked = await app.Services.Track(() => Collect(app, 1, 2, 3), allowFailures: true, Token);
        Assert.Equal(3, tracked.Jobs.Count);
        Assert.Single(tracked.Failures);
    }

    /// <summary>It can only be part of one trace, so it points to the others.</summary>
    [Fact]
    public async Task A_batch_knows_all_that_caused_it()
    {
        ConcurrentQueue<Activity> activities = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Telemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var app = await Start();
        await app.Open("board");
        await Collect(app, 1, 2, 3);
        var traces = new[] { 1, 2, 3 }.Select(_ => ActivityTraceId.CreateRandom()).ToArray();
        for (var i = 0; i < 3; i++)
        {
            await app.Scalar<object>($"UPDATE boards.jobs SET trace_parent = '00-{traces[i]}-{ActivitySpanId.CreateRandom()}-01' WHERE args::json->>'Number' = '{i + 1}'");
        }

        await app.RunDueWork();
        var batch = Assert.Single(activities, activity => traces.Contains(activity.TraceId));
        Assert.Equal(3, batch.GetTagItem("ryoiki.batch"));
        Assert.Equal(
            traces.Select(trace => $"{trace}").Order(StringComparer.Ordinal),
            batch.Links.Select(link => $"{link.Context.TraceId}").Append($"{batch.TraceId}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task All_hosts_share_a_limit()
    {
        await using var app = await Start();
        await Move(app, 20);
        JobRunner<BoardsDb>[] hosts = [Limited(app, 7, 8), Limited(app, 7, 8), Limited(app, 7, 1)];
        await RunAll();
        Assert.Equal(7, _ran.Count);

        // Waiting uses up no attempt, and nobody holds what waits.
        Assert.Equal(13L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE attempts = 0 AND lease_token IS NULL AND lease_until IS NULL"));
        _clock.Advance(TimeSpan.FromSeconds(59));
        await RunAll();
        Assert.Equal(7, _ran.Count);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await RunAll();
        Assert.Equal(14, _ran.Count);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RunAll();
        Assert.Equal(20, _ran.Count);
        Assert.Equal(1, await app.Scalar<int>("SELECT max(attempts) FROM boards.jobs"));

        Task RunAll() => Task.WhenAll(hosts.Select(async host =>
        {
            while (await host.RunOnce(Token) > 0)
            {
            }
        }));
    }

    [Fact]
    public async Task Time_goes_from_one_limit_to_the_next()
    {
        List<int> minutes = [];
        _move = (_, _) =>
        {
            minutes.Add((int)(_clock.GetUtcNow() - ShopApp.Start).TotalMinutes);
            return Task.FromResult(Result.Ok);
        };
        await using var app = await Start(options => options.Queue("keyed", queue => queue.Limit = new(2, TimeSpan.FromMinutes(1))));
        await Move(app, 5);
        await app.Services.RunUntil(ShopApp.Start.AddMinutes(10), _clock.SetUtcNow, Token);
        Assert.Equal([0, 0, 1, 1, 2], minutes);
    }

    [Fact]
    public async Task What_did_not_have_to_run_does_not_count_for_the_limit()
    {
        await using var app = await Start(options => options.Queue("keyed", queue => queue.Limit = new(2, TimeSpan.FromMinutes(1))));
        await Move(app, 3);
        _clock.Advance(TimeSpan.FromHours(1));
        await Move(app, 3);
        await app.RunDueWork();
        Assert.Equal(2, _ran.Count);
    }

    [Fact]
    public async Task A_batch_counts_once_for_the_limit()
    {
        await using var app = await Start(options => options.Queue("batches", queue => queue.Limit = new(2, TimeSpan.FromMinutes(1))));
        await app.Open("board");
        await Collect(app, [.. Enumerable.Range(1, 12)]);
        await app.RunDueWork();
        Assert.Equal(["1 2 3 4 5", "6 7 8 9 10"], _ran);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();
        Assert.Equal("11 12", _ran.Last());
        Assert.Equal(1, await app.Scalar<int>("SELECT max(attempts) FROM boards.jobs"));
    }

    /// <summary>Each of them needs its own turn after that, and must not end up in the next batch instead.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_batch_that_fails_is_not_tried_again_as_one_when_the_limit_is_used_up(int limit)
    {
        _collect = (numbers, _) => Task.FromResult(numbers.Contains(2) ? No : Result.Ok);
        await using var app = await Start(options =>
        {
            options.MaxAttempts = 1;
            options.Queue("batches", queue => queue.Limit = new(limit, TimeSpan.FromMinutes(1)));
        });
        await app.Open("board");
        await Collect(app, 1, 2, 3);
        await app.Services.RunUntil(ShopApp.Start.AddMinutes(10), _clock.SetUtcNow, Token);
        Assert.Equal(["1 2 3", "1", "2", "3"], _ran);
        Assert.Equal(["1 done 1", "2 dead 1", "3 done 1"], await Jobs(app));
    }

    [Fact]
    public async Task Events_can_be_limited_and_starting_over_forgets_it()
    {
        await using var app = await Start(options => options.Events(events => events.Limit = new(1, TimeSpan.FromMinutes(1))));
        for (var round = 1; round <= 2; round++)
        {
            await app.Commit((store, _) => Task.FromResult<object>(store.Add(
                Board.Start(BoardId.New(), "events").Then(board => board.Tell(new Opened(1, 1))).Then(board => board.Tell(new Opened(2, 2))))));
            await app.RunDueWork();
            Assert.Equal(round, _ran.Count);
            await app.Services.ClearWork(Token);
        }

        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.work_limits"));
    }

    [Fact]
    public async Task A_job_can_have_more_time_than_others()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken lease = default;
        _move = async (_, token) =>
        {
            lease = token;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Result.Ok;
        };
        await using var app = await Start();
        await app.Enqueue(jobs => Study.Enqueue(jobs, new(1), _clock.GetUtcNow()));
        var running = Host(app, null).RunOnce(Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.Equal(ShopApp.Start.AddMinutes(5).UtcDateTime, await app.Scalar<DateTime>("SELECT lease_until FROM boards.jobs"));

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(lease.IsCancellationRequested);
        Assert.Equal(0, await Host(app, null).RunOnce(Token));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await running);
        Assert.Contains("its lease of 00:05:00", await app.Scalar<string>("SELECT failure FROM boards.jobs"), StringComparison.Ordinal);
    }

    private Task<BoardApp> Start(Action<WorkerOptions>? workers = null, Action<IServiceCollection>? replace = null) => BoardApp.Start(
        postgres, clock: _clock, replace: replace,
        workers: options =>
        {
            options.Jitter = 0;
            workers?.Invoke(options);
        },
        move: new((_, number, token) =>
        {
            _ran.Enqueue($"{number}");
            return _move(number, token);
        }),
        collect: new((numbers, token) =>
        {
            _ran.Enqueue(string.Join(' ', numbers));
            return _collect(numbers, token);
        }));

    private static JobRunner<BoardsDb> Host(BoardApp app, string? queue, WorkerOptions? options = null) => new(
        app.Services.GetRequiredService<IServiceScopeFactory>(), app.Services.GetRequiredService<TimeProvider>(), options ?? new WorkerOptions(),
        app.Services.GetServices<JobDefinition>(), NullLogger<JobRunner<BoardsDb>>.Instance, queue);

    private static JobRunner<BoardsDb> Limited(BoardApp app, int limit, int parallelism) => Host(app, "keyed", new WorkerOptions().Queue("keyed", queue =>
    {
        queue.Limit = new(limit, TimeSpan.FromMinutes(1));
        queue.Parallelism = parallelism;
    }));

    private Task Collect(BoardApp app, params int[] numbers) => app.Enqueue(jobs =>
    {
        foreach (var number in numbers)
        {
            Boards.Collect.Enqueue(jobs, new("board", number), _clock.GetUtcNow());
        }
    });

    /// <summary>Each about something else.</summary>
    private Task Move(BoardApp app, int count) => app.Enqueue(jobs =>
    {
        for (var number = 1; number <= count; number++)
        {
            Boards.Move.Enqueue(jobs, new(number, number), _clock.GetUtcNow());
        }
    });

    /// <summary>The number of each job, what became of it, and its attempts.</summary>
    private static async Task<string[]> Jobs(BoardApp app) => (await app.Scalar<string>("""
        SELECT string_agg(concat_ws(' ', args::json->>'Number',
            CASE WHEN dead_at IS NOT NULL THEN 'dead' WHEN done_at IS NULL THEN 'waiting' ELSE coalesce(failure_kind, 'done') END, attempts),
            E'\n' ORDER BY (args::json->>'Number')::int) FROM boards.jobs
        """)).Split('\n');
}
