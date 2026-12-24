using System.Collections.Concurrent;
using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Jobs and events about the same thing, which run one after another.</summary>
public sealed class OrderTests(Postgres postgres)
{
    private const string Locks = "SELECT count(*) FROM boards.work_locks WHERE scope <> '*cleaning'";

    private readonly FakeTimeProvider _clock = new(ShopApp.Start);
    private readonly ConcurrentQueue<string> _ran = new();

    private Func<int, int, CancellationToken, Task<Result>> _move = (_, _, _) => Task.FromResult(Result.Ok);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Jobs_about_one_thing_run_in_order_on_all_hosts_and_others_meanwhile()
    {
        const int things = 5, each = 8;
        var moves = new Moves();
        _move = moves.Move;
        await using var app = await Start(clock: TimeProvider.System);
        await app.Enqueue(jobs => Enqueue(jobs, DateTimeOffset.UtcNow, from number in Enumerable.Range(1, each) from thing in Enumerable.Range(1, things) select (thing, number)));

        JobRunner<BoardsDb>[] hosts = [Host(app, 4), Host(app, 4), Host(app, 1)];
        await Task.WhenAll(hosts.Select(host => Eventually(async () =>
        {
            await host.RunOnce(Token);
            return moves.Ended == things * each;
        })));

        Assert.All(moves.Order.GroupBy(move => move.Thing), moved => Assert.Equal(Enumerable.Range(1, each), moved.Select(move => move.Number)));
        Assert.Equal(1, moves.MostOfOne);
        Assert.InRange(moves.Most, 2, things);
        Assert.Equal(0L, await app.Scalar<long>(Locks));
        Assert.Equal(1, await app.Scalar<int>("SELECT max(attempts) FROM boards.jobs"));
    }

    /// <summary>What was committed late is first in order, but must not start in the middle of what already runs.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task What_is_committed_late_waits_for_what_already_runs(int parallelism)
    {
        var (started, end) = (Source(), Source());
        _move = async (_, number, token) =>
        {
            if (number == 2)
            {
                started.SetResult();
                await end.Task.WaitAsync(token);
            }

            return Result.Ok;
        };
        await using var app = await Start();
        await Move(app, (1, 2));
        var running = Host(app, 1).RunOnce(Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);

        await Move(app, (1, 1), (2, 1));
        await app.Scalar<object>("UPDATE boards.jobs SET created_at = created_at - interval '1 minute' WHERE args::json->>'Number' = '1'");
        var other = Host(app, parallelism);
        Assert.Equal(1, await other.RunOnce(Token));
        Assert.Equal(0, await other.RunOnce(Token));
        Assert.Equal(["1:2", "2:1"], _ran);

        end.SetResult();
        Assert.Equal(1, await running);
        Assert.Equal(1, await other.RunOnce(Token));
        Assert.Equal(["1:2", "2:1", "1:1"], _ran);
        Assert.Equal("1,1,1", await Attempts(app));
    }

    /// <summary>A worker takes several at once, and until the last of them starts there may be an earlier one.</summary>
    [Fact]
    public async Task What_is_committed_late_goes_before_what_was_only_claimed()
    {
        BoardApp? late = null;
        _move = async (thing, _, _) =>
        {
            if (thing == 2)
            {
                await Move(late!, (1, 1));
                await late!.Scalar<object>("UPDATE boards.jobs SET created_at = created_at - interval '1 minute' WHERE args::json->>'Number' = '1'");
            }

            return Result.Ok;
        };
        await using var app = late = await Start();
        await Move(app, (2, 3), (1, 2));
        await app.RunDueWork();
        Assert.Equal(["2:3", "1:1", "1:2"], _ran);
        Assert.Equal("1,1,1", await Attempts(app));
    }

    [Fact]
    public async Task What_fails_holds_back_what_is_about_the_same_thing_only()
    {
        var fails = true;
        _move = (thing, number, _) => Task.FromResult(fails && (thing, number) == (1, 1) ? No : Result.Ok);
        await using var app = await Start();
        await Move(app, (1, 1), (1, 2), (2, 1), (2, 2));
        await app.RunDueWork();
        Assert.Equal(["1:1", "2:1", "2:2"], _ran.Order(StringComparer.Ordinal));

        // What comes later waits as well.
        fails = false;
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await Move(app, (1, 3));
        await app.RunDueWork();
        Assert.Equal(3, _ran.Count);
        await Pass(app, TimeSpan.FromSeconds(3));
        Assert.Equal(["1:1", "1:2", "1:3"], _ran.Skip(3));
    }

    [Fact]
    public async Task A_worker_that_runs_one_after_another_takes_several_about_one_thing()
    {
        var fails = false;
        _move = (_, number, _) => Task.FromResult(fails && number == 2 ? No : Result.Ok);
        await using var app = await Start();
        await Move(app, (1, 1), (1, 2), (2, 1), (1, 3));
        Assert.Equal(4, await Host(app, 1).RunOnce(Token));
        Assert.Equal(["1:1", "1:2", "2:1", "1:3"], _ran);

        // What it took together with one that fails goes back untouched.
        fails = true;
        await Move(app, (1, 1), (1, 2), (1, 3));
        Assert.Equal(2, await Host(app, 1).RunOnce(Token));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE attempts = 0 AND lease_token IS NULL AND lease_until IS NULL"));
    }

    /// <summary>What was queued first is due last here, and outside of what a worker takes at once.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task What_is_due_in_another_order_runs_as_it_was_queued(int parallelism)
    {
        await using var app = await Start(options => (options.BatchSize, _) = (2, options.Queue("keyed", queue => queue.Parallelism = parallelism)));
        await app.Enqueue(jobs =>
        {
            for (var number = 1; number <= 6; number++)
            {
                Boards.Move.Enqueue(jobs, new(1, number), _clock.GetUtcNow().AddMinutes(10 - number));
            }
        });
        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["1:1", "1:2", "1:3", "1:4", "1:5", "1:6"], _ran);
    }

    [Fact]
    public async Task What_is_given_up_holds_back_nothing()
    {
        _move = (_, number, _) => Task.FromResult(number == 1 ? No : Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = 2);
        await Move(app, (1, 1), (1, 2));
        await app.RunDueWork();
        await Pass(app, TimeSpan.FromSeconds(3));
        Assert.Equal(["1:1", "1:1", "1:2"], _ran);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task Time_goes_from_one_to_the_next_although_they_wait_for_each_other()
    {
        var failures = 2;
        _move = (_, number, _) => Task.FromResult(number == 1 && failures-- > 0 ? No : Result.Ok);
        await using var app = await Start();
        await Move(app, (1, 1), (1, 2));
        await app.Services.RunUntil(ShopApp.Start.AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal(["1:1", "1:1", "1:1", "1:2"], _ran);
    }

    [Fact]
    public async Task What_was_moved_to_another_time_holds_back_nothing()
    {
        await using var app = await Start();
        await Move(app, (1, 1));
        await app.Enqueue(jobs => Boards.Move.Reschedule(jobs, 1, _clock.GetUtcNow().AddMinutes(10)));
        await Move(app, (1, 2));
        await app.RunDueWork();
        Assert.Equal(["1:2"], _ran);
        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["1:2", "1:1"], _ran);
    }

    /// <summary>A newer one replaces it, so waiting for its next attempt would be for nothing. But they still do not overlap.</summary>
    [Fact]
    public async Task Of_jobs_that_replace_each_other_the_last_one_only_waits_while_another_runs()
    {
        var (started, end) = (Source(), Source());
        List<int> asked = [];
        await using var app = await BoardApp.Start(postgres, clock: _clock, ping: new(async (_, number) =>
        {
            asked.Add(number);
            if (number == 1)
            {
                started.SetResult();
                await end.Task;
                return No;
            }

            return Result.Ok;
        }));
        await app.Enqueue(jobs => Digest.Enqueue(jobs, new("a", 1), _clock.GetUtcNow()));
        var running = Host(app, 1, null).RunOnce(Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await app.Enqueue(jobs => Digest.Enqueue(jobs, new("a", 2), _clock.GetUtcNow()));
        Assert.Equal(0, await app.RunDueWork());

        end.SetResult();
        await running;
        await app.RunDueWork();
        Assert.Equal([1, 2], asked);
        Assert.Equal("replaced", await app.Scalar<string>("SELECT failure_kind FROM boards.jobs WHERE args::json->>'Number' = '1'"));
    }

    [Fact]
    public async Task A_shutdown_lets_another_host_go_on_at_once()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stops = true;
        _move = async (_, _, token) =>
        {
            if (stops)
            {
                await stopping.CancelAsync();
                await Task.Delay(Timeout.Infinite, token);
            }

            return Result.Ok;
        };
        await using var app = await Start();
        await Move(app, (1, 1), (1, 2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Host(app, 1).RunOnce(stopping.Token));
        Assert.Equal(0L, await app.Scalar<long>(Locks));
        Assert.Equal("0,0", await Attempts(app));

        stops = false;
        await app.RunDueWork();
        Assert.Equal(["1:1", "1:1", "1:2"], _ran);
    }

    /// <summary>Its worker died after it had taken the lock, and before the job could count as started.</summary>
    [Fact]
    public async Task What_a_dead_worker_held_is_free_when_its_lease_is_over()
    {
        await using var app = await Start();
        await Move(app, (1, 1), (2, 1));
        await app.Scalar<object>($"INSERT INTO boards.work_locks (scope, key, lease_token, lease_until) VALUES ('move', '1', gen_random_uuid(), '{ShopApp.Start.AddMinutes(1):O}')");
        await app.RunDueWork();
        Assert.Equal(["2:1"], _ran);
        await Pass(app, TimeSpan.FromMinutes(1));
        Assert.Equal(["2:1", "1:1"], _ran);
        Assert.Equal(0L, await app.Scalar<long>(Locks));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Events_about_one_thing_are_handled_in_order_whatever_they_are(int parallelism)
    {
        var fails = true;
        _move = (thing, number, _) => Task.FromResult(fails && (thing, number) == (1, 2) ? No : Result.Ok);
        await using var app = await Start(options => options.Events(events => events.Parallelism = parallelism));
        await Tell(app, new Opened(1, 1), new Closed(1, 2), new Opened(1, 3), new Opened(2, 1), new Closed(2, 2));
        await app.RunDueWork();
        Assert.Equal(["1:1", "1:2"], Of(1));
        Assert.Equal(["2:1", "2:2"], Of(2));

        fails = false;
        await Pass(app, TimeSpan.FromSeconds(3));
        Assert.Equal(["1:1", "1:2", "1:2", "1:3"], Of(1));
        Assert.Equal(0L, await app.Scalar<long>(Locks));
    }

    [Fact]
    public async Task Workers_handle_events_about_different_things_at_the_same_time()
    {
        const int things = 4, each = 5;
        var moves = new Moves();
        _move = moves.Move;
        await using var app = await Start(
            options =>
            {
                options.Enabled = true;
                options.KeepDone = TimeSpan.FromDays(1);
                options.Events(events => events.Parallelism = 4);
            },
            TimeProvider.System);
        await app.Scalar<object>("""
            INSERT INTO boards.outbox (id, name, event_version, payload, created_at, due_at, done_at, attempts)
            VALUES (gen_random_uuid(), 'old', 1, '{}', now() - interval '2 days', now() - interval '2 days', now() - interval '2 days', 1)
            """);
        await Tell(app, [.. from number in Enumerable.Range(1, each) from thing in Enumerable.Range(1, things) select new Opened(thing, number)]);
        await app.Start();
        await Eventually(() => Task.FromResult(moves.Ended == things * each));
        await Eventually(async () => await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE name = 'old'") == 0);
        await app.Stop();

        Assert.All(moves.Order.GroupBy(move => move.Thing), moved => Assert.Equal(Enumerable.Range(1, each), moved.Select(move => move.Number)));
        Assert.Equal(1, moves.MostOfOne);
        Assert.InRange(moves.Most, 2, things);
    }

    [Fact]
    public async Task An_event_that_was_corrected_is_about_what_it_says_now()
    {
        _move = (_, number, _) => Task.FromResult(number == 1 ? No : Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = 1);
        await Tell(app, new Opened(1, 1));
        await app.RunDueWork();
        Assert.Equal("Int32:1", await app.Scalar<string>("SELECT key FROM boards.outbox"));

        var dead = app.Services.GetServices<IDeadWork>().Single(work => work.Type == WorkType.Event);
        Assert.True((await dead.List(new DeadFilter(), null, 10, false, Token)).TryGetValue(out Page<DeadItem>? page));
        Assert.True((await dead.Retry(page!.Items[0].Id, """{ "Thing": 2, "Number": 2 }""", Token)).Succeeded);
        Assert.Equal("Int32:2", await app.Scalar<string>("SELECT key FROM boards.outbox"));
    }

    private static Result No => new DomainError("move.no", "No.");

    private static TaskCompletionSource Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IEnumerable<string> Of(int thing) => _ran.Where(move => move.StartsWith($"{thing}:", StringComparison.Ordinal));

    private Task<BoardApp> Start(Action<WorkerOptions>? workers = null, TimeProvider? clock = null) => BoardApp.Start(
        postgres, clock: clock ?? _clock, workers: options =>
        {
            options.Jitter = 0;
            options.PollInterval = TimeSpan.FromMilliseconds(200);
            workers?.Invoke(options);
        },
        move: new((thing, number, token) =>
        {
            _ran.Enqueue($"{thing}:{number}");
            return _move(thing, number, token);
        }));

    /// <summary>The worker of another host.</summary>
    private static JobRunner<BoardsDb> Host(BoardApp app, int parallelism, string? queue = "keyed") => new(
        app.Services.GetRequiredService<IServiceScopeFactory>(), app.Services.GetRequiredService<TimeProvider>(),
        new WorkerOptions().Queue("keyed", options => options.Parallelism = parallelism), app.Services.GetServices<JobDefinition>(),
        NullLogger<JobRunner<BoardsDb>>.Instance, queue);

    private Task Move(BoardApp app, params (int Thing, int Number)[] moves) => app.Enqueue(jobs => Enqueue(jobs, _clock.GetUtcNow(), moves));

    private static void Enqueue(IJobScheduler jobs, DateTimeOffset due, IEnumerable<(int Thing, int Number)> moves)
    {
        foreach (var (thing, number) in moves)
        {
            Boards.Move.Enqueue(jobs, new(thing, number), due);
        }
    }

    private static async Task Tell(BoardApp app, params IEvent[] events) => Assert.True((await app.Commit((store, _) =>
        Task.FromResult<object>(store.Add(events.Aggregate(
            Board.Start(BoardId.New(), "events"), (board, what) => board.Then(open => open.Tell(what))))))).Succeeded);

    private static async Task<string> Attempts(BoardApp app) => await app.Scalar<string>("SELECT string_agg(attempts::text, ',') FROM boards.jobs");

    private async Task Pass(BoardApp app, TimeSpan time)
    {
        _clock.Advance(time);
        await app.RunDueWork();
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    /// <summary>Moves that take a moment, and what happens at the same time.</summary>
    private sealed class Moves
    {
        private readonly Lock _lock = new();
        private readonly List<int> _running = [];

        public List<(int Thing, int Number)> Order { get; } = [];

        public int Ended { get; private set; }

        public int Most { get; private set; }

        public int MostOfOne { get; private set; }

        public async Task<Result> Move(int thing, int number, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _running.Add(thing);
                Order.Add((thing, number));
                Most = Math.Max(Most, _running.Count);
                MostOfOne = Math.Max(MostOfOne, _running.Count(running => running == thing));
            }

            await Task.Delay(Random.Shared.Next(1, 20), cancellationToken);
            lock (_lock)
            {
                _running.Remove(thing);
                Ended++;
            }

            return Result.Ok;
        }
    }
}
