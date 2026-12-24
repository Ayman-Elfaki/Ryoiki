using System.Collections.Concurrent;
using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>What becomes of events and jobs that fail.</summary>
public sealed class FailureTests(Postgres postgres)
{
    private const string Lost = "SELECT count(*) FROM boards.outbox WHERE name = 'boards.ping_lost'";
    private const string LostPayload = "SELECT string_agg(payload::text, ';') FROM boards.outbox WHERE name = 'boards.ping_lost'";

    private static readonly DateTimeOffset _start = ShopApp.Start;

    private readonly FakeTimeProvider _clock = new(_start);
    private readonly ConcurrentQueue<string> _asked = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>What the rules of <see cref="Echo"/> and <see cref="Ping"/> say about each of these.</summary>
    public static TheoryData<string, string> Cases => new()
    {
        { "odd", "skipped OddException: odd" },
        { "very odd", "skipped VeryOddException: very odd" },
        { "argument", "dead ArgumentException: argument" },
        { "range", "dead ArgumentOutOfRangeException: range" },
        { "null", "waiting ArgumentNullException: null" },
        { "wrapped", "waiting InvalidOperationException: wrapped" },
        { "ping.refused", "dead ping.refused: No." },
        { "ping.old", "skipped ping.old: No." },
        { "ping.else", "waiting ping.else: No." },
    };

    private static Result Fail(string how) => how switch
    {
        "odd" => throw new OddException(how),
        "very odd" => throw new VeryOddException(how),
        "argument" => throw new ArgumentException(how),
        "range" => throw new ArgumentOutOfRangeException(null, how),
        "null" => throw new ArgumentNullException(null, how),
        "timeout" => throw new TimeoutException(how),
        "wrapped" => throw new InvalidOperationException(how, new ArgumentException("inner")),
        "" => Result.Ok,
        _ => new DomainError(how, "No."),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_rule_decides_what_becomes_of_a_job(string how, string expected)
    {
        await using var app = await Start((_, _) => Fail(how));
        await Enqueue(app, 7);
        await app.RunDueWork();

        Assert.Equal(expected, await State(app, "jobs", "ping"));
        Assert.Equal(expected.StartsWith("dead", StringComparison.Ordinal) ? 1L : 0L, await app.Scalar<long>(Lost));
        Assert.Equal(["job 7"], _asked);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_rule_decides_what_becomes_of_an_event(string how, string expected)
    {
        await using var app = await Start((by, _) => by == "echo" ? Fail(how) : Result.Ok);
        await Raise(app, 7);
        await app.RunDueWork();

        Assert.Equal(expected.Insert(expected.IndexOf(' ', StringComparison.Ordinal) + 1, "boards.Echo: "), await State(app, "outbox", "boards.pinged"));
        Assert.Equal(expected.StartsWith("dead", StringComparison.Ordinal) ? 1L : 0L, await app.Scalar<long>(Lost));

        // What it had queued before it failed is gone, whatever comes of it.
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs"));

        // Whoever is done with an event is not asked again, also if that means that it did not matter.
        _asked.Clear();
        await app.Scalar<object>("UPDATE boards.outbox SET done_at = NULL, dead_at = NULL, attempts = 1, due_at = created_at WHERE name = 'boards.pinged'");
        await app.RunDueWork();
        Assert.Equal(expected.StartsWith("waiting", StringComparison.Ordinal) ? ["echo 7"] : [], _asked);
    }

    [Fact]
    public async Task Failures_with_the_same_cause_are_of_the_same_kind()
    {
        await using var app = await Start((by, number) => Fail(number == 3 ? "ping.refused" : number == 2 ? "range" : "argument"));
        await Enqueue(app, 1, 2, 3, 4);
        await app.RunDueWork();

        const string at = $"at {nameof(Ryoiki)}.{nameof(Integration)}.{nameof(Tests)}.{nameof(FailureTests)}.{nameof(Fail)}";
        Assert.Equal(
            $"2 ArgumentException {at};1 ArgumentOutOfRangeException {at};1 ping.refused",
            await app.Scalar<string>("SELECT string_agg(n || ' ' || failure_kind, ';' ORDER BY failure_kind COLLATE \"C\") FROM (SELECT count(*) AS n, failure_kind FROM boards.jobs GROUP BY failure_kind) AS kinds"));
    }

    [Fact]
    public async Task The_rules_of_a_handler_come_before_those_of_the_host()
    {
        await using var app = await Start(
            (_, number) => Fail(number == 1 ? "very odd" : "ping.old"),
            options => options.OnError<Exception>(Reaction.Retry).OnError<VeryOddException>(Reaction.GiveUp).OnError("ping.old", Reaction.GiveUp));
        await Raise(app, 1);
        await Raise(app, 2);
        await app.RunDueWork();

        // The first handler skips both, although the host has a rule for the very same type and code. The second has only the host's.
        Assert.Equal(
            "boards.Echo Skipped;boards.Echo Skipped;boards.SecondEcho GaveUp;boards.SecondEcho GaveUp",
            await app.Scalar<string>("SELECT string_agg(handler || ' ' || outcome, ';' ORDER BY handler) FROM boards.inbox"));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE dead_at IS NOT NULL AND failure LIKE 'boards.SecondEcho: %'"));
    }

    [Fact]
    public async Task A_rule_of_a_workflow_holds_for_its_events_and_its_timeouts()
    {
        await using var app = await Start((_, _) => Result.Ok);
        await Publish(app, new AlarmSet(AlarmId.New(), IsBroken: true));
        await app.RunDueWork();
        Assert.Equal("skipped boards.Alarm: OddException: Broken.", await State(app, "outbox", "boards.alarm_set"));

        await Publish(app, new AlarmSet(AlarmId.New(), IsBroken: false));
        await app.Services.RunUntil(_start.AddHours(1), _clock.SetUtcNow, Token);
        Assert.StartsWith("skipped VeryOddException: No bell", await State(app, "jobs", "Alarm.Armed.Ring"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_rule_that_cannot_work_is_refused_at_startup()
    {
        var options = new WorkerOptions().OnError<TimeoutException>(Reaction.Skip).OnError("a", Reaction.Pause, TimeSpan.FromMinutes(1));
        Assert.Throws<ArgumentException>(() => options.OnError<TimeoutException>(Reaction.GiveUp));
        Assert.Throws<ArgumentException>(() => options.OnError("a", Reaction.GiveUp));
        Assert.Throws<ArgumentException>(() => options.OnError(" ", Reaction.GiveUp));
        Assert.Throws<ArgumentException>(() => options.OnError("b", Reaction.Pause));
        Assert.Throws<ArgumentException>(() => options.OnError("b", Reaction.Pause, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => options.OnError("b", Reaction.Skip, TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(null, 0.2)]
    [InlineData(0.0, 0.0)]
    [InlineData(1.0, 1.0)]
    public async Task Chance_only_makes_the_wait_longer(double? jitter, double most)
    {
        await using var app = await Start((_, _) => Fail("ping.else"), options =>
        {
            options.Jitter = jitter ?? options.Jitter;
            options.RetryDelay = _ => TimeSpan.FromSeconds(100);
        });
        await Enqueue(app, [.. Enumerable.Range(1, 60)]);
        await app.RunDueWork();

        var seconds = $"extract(epoch FROM due_at - '{_start:O}')";
        Assert.InRange(await app.Scalar<decimal>($"SELECT min({seconds}) FROM boards.jobs"), 100m, 100m + (decimal)(most * 50));
        Assert.InRange(await app.Scalar<decimal>($"SELECT max({seconds}) FROM boards.jobs"), 100m + (decimal)(most * 50), 100m + (decimal)(most * 100));
    }

    [Fact]
    public async Task A_pause_holds_back_everything_in_the_queue_but_no_other_queue()
    {
        var isDown = true;
        await using var app = await Start((by, number) => by == "job" && number == 1 && isDown ? Fail("timeout") : Result.Ok);
        await Enqueue(app, 1);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await Enqueue(app, 2);
        await Raise(app, 3);
        await app.RunDueWork();

        // The second had been taken together with the first, and went back untouched.
        Assert.Equal(["job 1"], _asked.Where(asked => asked.StartsWith("job", StringComparison.Ordinal)));
        Assert.Contains("echo 3", _asked);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping' AND attempts = 0 AND lease_token IS NULL"));
        var until = _clock.GetUtcNow().AddMinutes(10);
        Assert.Equal([null, until, null, null, null], (await Status(app)).Select(status => status.PausedUntil));

        isDown = false;
        List<DateTimeOffset> stops = [];
        await app.Services.RunUntil(_start.AddMinutes(9), Stop, Token);
        Assert.DoesNotContain("job 2", _asked);
        await app.Services.RunUntil(_start.AddMinutes(11), Stop, Token);
        Assert.Contains(until, stops);
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping' AND done_at IS NOT NULL"));
        Assert.All(await Status(app), status => Assert.Null(status.PausedUntil));

        void Stop(DateTimeOffset time)
        {
            stops.Add(time);
            _clock.SetUtcNow(time);
        }
    }

    /// <summary>Whatever comes next would fail as well, also if this was the last attempt of the one that found out.</summary>
    [Fact]
    public async Task Work_that_is_given_up_can_still_pause_its_queue()
    {
        await using var app = await Start((by, _) => Fail(by == "second" ? "" : "timeout"), options => options.MaxAttempts = 1);
        await Enqueue(app, 1);
        await Raise(app, 2);
        await app.RunDueWork();

        Assert.StartsWith("dead", await State(app, "jobs", "ping"), StringComparison.Ordinal);
        Assert.StartsWith("dead boards.Echo", await State(app, "outbox", "boards.pinged"), StringComparison.Ordinal);
        var until = _start.AddMinutes(10);
        Assert.Equal([until, until, null, null, null], (await Status(app)).Select(status => status.PausedUntil));
    }

    [Fact]
    public async Task A_breaker_pauses_a_queue_in_which_too_much_fails_until_it_works_again()
    {
        var isDown = true;
        await using var app = await Start((_, _) => Fail(isDown ? "ping.else" : ""), options =>
        {
            options.Jitter = 0;
            options.Breaker = new(0.5, 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        });
        await Enqueue(app, [.. Enumerable.Range(1, 10)]);
        await app.RunDueWork();
        Assert.Equal(4, _asked.Count);
        Assert.Equal((6L, 4L), await Untouched(app));

        var health = await app.In(services => services.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token));
        Assert.Equal(HealthStatus.Degraded, health.Status);
        Assert.Contains("boards.jobs: paused until", health.Entries["ryoiki"].Description, StringComparison.Ordinal);

        // It still does not work: four more are enough to find out.
        _clock.Advance(TimeSpan.FromMinutes(5));
        await app.RunDueWork();
        Assert.Equal(8, _asked.Count);

        isDown = false;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await app.RunDueWork();
        Assert.Equal(10L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL"));
        health = await app.In(services => services.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token));
        Assert.Equal(HealthStatus.Healthy, health.Status);
    }

    [Fact]
    public async Task A_breaker_needs_enough_failures_at_the_same_time()
    {
        await using var app = await Start(
            (_, number) => Fail(number % 4 == 0 ? "ping.refused" : ""),
            options => options.Breaker = new(0.5, 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));

        // One in four fails.
        await Enqueue(app, [.. Enumerable.Range(1, 20)]);
        await app.RunDueWork();
        Assert.Equal(20, _asked.Count);

        // Three fail every two minutes, which is never enough within one.
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            await Enqueue(app, 4, 8, 12);
            await app.RunDueWork();
            Assert.All(await Status(app), status => Assert.Null(status.PausedUntil));
        }

        Assert.Equal(29, _asked.Count);
    }

    /// <summary>With real workers and time, and several jobs at once.</summary>
    [Fact]
    public async Task The_workers_go_on_after_a_pause()
    {
        var runs = new ConcurrentQueue<DateTimeOffset>();
        var isDown = true;
        var pause = TimeSpan.FromSeconds(2);
        await using var app = await BoardApp.Start(
            postgres,
            hold: new((_, _) =>
            {
                runs.Enqueue(DateTimeOffset.UtcNow);
                return Volatile.Read(ref isDown) ? throw new InvalidOperationException("Down.") : Task.CompletedTask;
            }),
            workers: options =>
            {
                options.Enabled = true;
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.RetryDelay = _ => TimeSpan.FromMilliseconds(1);
                options.Queue("slow", queue => (queue.Parallelism, queue.Breaker) = (2, new(1, 2, TimeSpan.FromMinutes(1), pause)));
            });
        await app.Enqueue(jobs =>
        {
            for (var i = 0; i < 6; i++)
            {
                Hold.Enqueue(jobs, new(i), DateTimeOffset.UtcNow);
            }
        });
        await app.Start();

        // What the health check looks at is what the workers use.
        QueueStatus? paused = null;
        for (var i = 0; i < 500 && paused is null; i++)
        {
            await Task.Delay(10, Token);
            paused = (await Status(app)).SingleOrDefault(status => status.PausedUntil is not null);
        }

        Volatile.Write(ref isDown, false);
        Assert.Equal("jobs.slow", paused?.Queue);
        for (var i = 0; i < 400 && await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL") < 6; i++)
        {
            await Task.Delay(50, Token);
        }

        await app.Stop();
        Assert.Equal(6L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL"));

        // One could still be about to start when the other one began the pause.
        var until = paused!.PausedUntil!.Value;
        Assert.InRange(runs.Count(at => at > until - pause && at < until), 0, 1);
        Assert.InRange(runs.Count(at => at >= until), 5, 6);
    }

    [Fact]
    public async Task Whoever_gives_up_tells_the_others_once()
    {
        await using var app = await Start((_, _) => Fail("ping.else"), options => (options.MaxAttempts, options.Jitter) = (3, 0));
        await Enqueue(app, 1);
        await Raise(app, 2);
        await app.Services.RunUntil(_start.AddHours(1), _clock.SetUtcNow, Token);

        Assert.Equal(3, _asked.Count(asked => asked == "job 1"));
        Assert.Equal(3, _asked.Count(asked => asked == "echo 2"));
        Assert.Equal(3, _asked.Count(asked => asked == "second 2"));
        Assert.Equal("dead Gave up after 3 attempts. ping.else: No.", await State(app, "jobs", "ping"));
        Assert.StartsWith("dead boards.", await State(app, "outbox", "boards.pinged"), StringComparison.Ordinal);
        Assert.Equal(2L, await app.Scalar<long>(Lost));
        var lost = await app.Scalar<string>(LostPayload);
        Assert.Contains("ping.else", lost, StringComparison.Ordinal);
        Assert.Contains("\"job\"", lost, StringComparison.Ordinal);
        Assert.Contains("\"echo\"", lost, StringComparison.Ordinal);
    }

    /// <summary>One handler is done with the event after its first attempt, but the other one only after its third.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_gave_up_is_not_asked_again_for_the_sake_of_another(bool isReplaced)
    {
        var second = 0;
        await using var app = await Start(
            (by, _) => Fail(by == "echo" ? "argument" : ++second < 3 ? "ping.else" : ""),
            replace: isReplaced
                ? services => services.ReplaceHandler("boards.Echo", (envelope, _) =>
                {
                    _asked.Enqueue($"echo {envelope.Read<Pinged>().Number}");
                    throw new ArgumentException("argument");
                })
                : null);
        await Raise(app, 5);
        await app.Services.RunUntil(_start.AddMinutes(10), _clock.SetUtcNow, Token);

        Assert.Equal(1, _asked.Count(asked => asked == "echo 5"));
        Assert.Equal(3, _asked.Count(asked => asked == "second 5"));
        Assert.Equal(1L, await app.Scalar<long>(Lost));
        Assert.Equal("dead boards.Echo: ArgumentException: argument", await State(app, "outbox", "boards.pinged"));
    }

    /// <summary>It has ended, so a shutdown at that very moment must not make it forget how.</summary>
    [Theory]
    [InlineData("argument", "GaveUp", 1L)]
    [InlineData("odd", "Skipped", 0L)]
    public async Task A_handler_that_ends_during_a_shutdown_is_done(string how, string outcome, long lost)
    {
        using var stopping = new CancellationTokenSource();
        await using var app = await Start((by, _) =>
        {
            if (by == "echo")
            {
                stopping.Cancel();
                return Fail(how);
            }

            return Result.Ok;
        });
        await Raise(app, 5);
        await RunOnce(app, stopping.Token);
        Assert.Equal(1L, await app.Scalar<long>($"SELECT count(*) FROM boards.inbox WHERE handler = 'boards.Echo' AND outcome = '{outcome}'"));

        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();
        Assert.Equal(["echo 5", "second 5"], _asked);
        Assert.Equal(lost, await app.Scalar<long>(Lost));
    }

    /// <summary>An attempt that a shutdown interrupts does not count. This one has to, or the next would look like the first one again.</summary>
    [Fact]
    public async Task A_shutdown_does_not_make_a_handler_give_up_twice()
    {
        using var stopping = new CancellationTokenSource();
        await using var app = await Start((by, _) =>
        {
            if (by == "second" && !stopping.IsCancellationRequested)
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            }

            return Fail(by == "echo" ? "argument" : "");
        });
        await Raise(app, 5);
        await RunOnce(app, stopping.Token);

        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE attempts = 1 AND lease_token IS NULL AND dead_at IS NULL"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();
        Assert.Equal(["echo 5", "second 5", "second 5"], _asked);
        Assert.Equal(1L, await app.Scalar<long>(Lost));
        Assert.Equal("dead boards.Echo: ArgumentException: argument", await State(app, "outbox", "boards.pinged"));
    }

    [Fact]
    public async Task A_dead_event_that_someone_retries_goes_only_to_the_handler_that_gave_up()
    {
        var isFixed = false;
        await using var app = await Start((by, _) => Fail(by == "echo" && !isFixed ? "argument" : ""));
        await Raise(app, 5);
        await app.RunDueWork();
        Assert.Equal("dead boards.Echo: ArgumentException: argument", await State(app, "outbox", "boards.pinged"));

        isFixed = true;
        await app.Scalar<object>("UPDATE boards.outbox SET dead_at = NULL, attempts = 0 WHERE dead_at IS NOT NULL");
        await app.RunDueWork();
        Assert.Equal("done", await State(app, "outbox", "boards.pinged"));
        Assert.Equal(["echo 5", "echo 5", "second 5"], _asked.Order(StringComparer.Ordinal));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.inbox WHERE outcome IS NULL"));
    }

    [Fact]
    public async Task Work_whose_worker_died_in_the_last_attempt_is_given_up_by_the_next()
    {
        await using var app = await Start((_, _) => Result.Ok);
        await Enqueue(app, 1);
        await Raise(app, 2);
        await app.Scalar<object>("UPDATE boards.jobs SET attempts = 16");
        await app.Scalar<object>("UPDATE boards.outbox SET attempts = 16");
        await app.RunDueWork();

        Assert.Empty(_asked);
        Assert.Equal(2L, await app.Scalar<long>(Lost));
        Assert.Contains("interrupted", await app.Scalar<string>(LostPayload), StringComparison.Ordinal);
        Assert.Equal("dead Gave up after 16 attempts. The last one never ended.", await State(app, "jobs", "ping"));
        Assert.Equal("dead boards.SecondEcho: Gave up after 16 attempts. The last one never ended.", await State(app, "outbox", "boards.pinged"));
    }

    /// <summary>Its handlers had finished before the worker died, so there is nothing to give up.</summary>
    [Fact]
    public async Task An_event_that_was_handled_before_its_worker_died_is_not_given_up()
    {
        await using var app = await Start((_, _) => Result.Ok);
        await Raise(app, 2);
        await app.RunDueWork();
        await app.Scalar<object>("UPDATE boards.outbox SET attempts = 16, done_at = NULL");
        await app.RunDueWork();

        Assert.Equal("done", await State(app, "outbox", "boards.pinged"));
        Assert.Equal(0L, await app.Scalar<long>(Lost));
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task A_job_that_runs_out_of_time_on_its_last_attempt_is_given_up()
    {
        await using var app = await BoardApp.Start(
            postgres,
            ping: new(async (_, _) =>
            {
                await Task.Delay(300, Token);
                throw new OperationCanceledException();
            }),
            workers: options => (options.MaxAttempts, options.LeaseDuration) = (1, TimeSpan.FromMilliseconds(100)));
        await app.Enqueue(jobs => Ping.Enqueue(jobs, new(1), DateTimeOffset.UtcNow));
        await app.RunDueWork();
        Assert.StartsWith("dead Gave up after 1 attempts. Did not finish", await State(app, "jobs", "ping"), StringComparison.Ordinal);
        Assert.Contains("timed_out", await app.Scalar<string>(LostPayload), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)] // It returns null.
    [InlineData(0)] // It throws.
    public async Task Work_can_end_without_an_event(int number)
    {
        await using var app = await Start((_, _) => Fail("ping.refused"));
        await Enqueue(app, number);
        await app.RunDueWork();
        Assert.Equal("dead ping.refused: No.", await State(app, "jobs", "ping"));
        Assert.Equal(0L, await app.Scalar<long>(Lost));
    }

    [Fact]
    public async Task Work_that_cannot_be_read_ends_without_an_event()
    {
        await using var app = await Start((_, _) => Result.Ok, options => options.MaxAttempts = 1);
        await Enqueue(app, 1);
        await Raise(app, 2);
        await app.Scalar<object>("UPDATE boards.jobs SET args = '[]'");
        await app.Scalar<object>("UPDATE boards.outbox SET payload = '[]'");
        await app.RunDueWork();

        Assert.StartsWith("dead Gave up after 1 attempts. JsonException", await State(app, "jobs", "ping"), StringComparison.Ordinal);
        Assert.StartsWith("dead boards.SecondEcho: Gave up after 1 attempts. JsonException", await State(app, "outbox", "boards.pinged"), StringComparison.Ordinal);
        Assert.Equal(0L, await app.Scalar<long>(Lost));
    }

    [Fact]
    public async Task A_job_is_dead_together_with_its_event_or_not_at_all()
    {
        await using var app = await Start((_, _) => Fail("ping.refused"), options => options.MaxAttempts = 1);
        await Enqueue(app, 1);
        await app.Scalar<object>("ALTER TABLE boards.outbox ADD CONSTRAINT refuse CHECK (name <> 'boards.ping_lost')");
        await Assert.ThrowsAnyAsync<Exception>(app.RunDueWork);
        Assert.Equal((0L, 0L), (await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL"), await app.Scalar<long>(Lost)));

        await app.Scalar<object>("ALTER TABLE boards.outbox DROP CONSTRAINT refuse");
        _clock.Advance(TimeSpan.FromMinutes(2));
        await app.RunDueWork();
        Assert.Equal((1L, 1L), (await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL"), await app.Scalar<long>(Lost)));
        Assert.Equal(["job 1"], _asked);
    }

    [Fact]
    public async Task A_handler_gives_up_together_with_its_event_or_not_at_all()
    {
        const string givenUp = "SELECT count(*) FROM boards.inbox WHERE outcome = 'GaveUp'";
        await using var app = await Start((by, _) => Fail(by == "echo" ? "ping.refused" : ""), options => options.MaxAttempts = 1);
        await Raise(app, 1);
        await app.Scalar<object>("ALTER TABLE boards.outbox ADD CONSTRAINT refuse CHECK (name <> 'boards.ping_lost')");
        await app.RunDueWork();

        // It has no attempt left, but nobody has been told yet.
        Assert.Contains("That could not be recorded yet.", await State(app, "outbox", "boards.pinged"), StringComparison.Ordinal);
        Assert.Equal((0L, 0L), (await app.Scalar<long>(givenUp), await app.Scalar<long>(Lost)));

        await app.Scalar<object>("ALTER TABLE boards.outbox DROP CONSTRAINT refuse");
        _clock.Advance(TimeSpan.FromMinutes(10));
        await app.RunDueWork();
        Assert.Equal((1L, 1L), (await app.Scalar<long>(givenUp), await app.Scalar<long>(Lost)));
        Assert.StartsWith("dead boards.Echo", await State(app, "outbox", "boards.pinged"), StringComparison.Ordinal);
        Assert.Equal(["echo 1", "second 1"], _asked);
    }

    [Fact]
    public async Task A_replaced_job_follows_the_rules_of_the_real_one()
    {
        await using var app = await Start((_, _) => Result.Ok, replace: services =>
            services.ReplaceJob<Ping.Args>("boards.ping", (args, _) => throw (args.Number == 1 ? new OddException("odd") : new ArgumentException("bad"))));
        var work = await app.Services.Track(() => Enqueue(app, 1, 2), allowFailures: true, Token);

        Assert.Empty(_asked);
        Assert.Contains("attempt 1, skipped: OddException: odd", $"{work}", StringComparison.Ordinal);
        Assert.IsType<Delivery.Dead>(Assert.Single(work.Failures).Outcome);
        Assert.Equal(new PingLost("job", 2, "ArgumentException", "bad"), Assert.Single(work.EventsOf<PingLost>()));
    }

    [Fact]
    public async Task A_feature_starts_over_when_someone_else_is_faster()
    {
        BoardApp app = null!;
        var id = BoardId.New();
        List<int> seen = [];
        app = await BoardApp.Start(postgres, ping: new(async (_, cards) =>
        {
            seen.Add(cards);
            if (seen.Count <= 2)
            {
                await app.In(services => services.GetRequiredService<AddCard.Handler>().Handle(new(id, $"theirs {cards}"), Token));
            }

            return Result.Ok;
        }));
        await using var _ = app;
        id = await app.Open("board");

        var result = await app.In(services => services.GetRequiredService<AddCardAgain.Handler>().Handle(new(id, "mine"), Token));
        Assert.True(result.Succeeded, $"{result}");
        Assert.Equal([0, 1, 2], seen);
        Assert.Equal(["theirs 0", "theirs 1", "mine"], await app.Cards(id));
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(0L, 1)] // The caller wants this very version, and it is gone.
    public async Task A_feature_does_not_start_over_for_ever(long? ahead, int runs)
    {
        BoardApp app = null!;
        var id = BoardId.New();
        var ran = 0;
        app = await BoardApp.Start(postgres, ping: new(async (_, _) =>
        {
            ran++;
            await app.In(services => services.GetRequiredService<AddCard.Handler>().Handle(new(id, "theirs"), Token));
            return Result.Ok;
        }));
        await using var _ = app;
        id = await app.Open("board");
        var version = ahead is null ? (long?)null : await app.Scalar<long>("SELECT version FROM boards.boards") + ahead;

        var result = await app.In(services => services.GetRequiredService<AddCardAgain.Handler>().Handle(new(id, "mine", version), Token));
        Assert.True(result.TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.Equal(runs, ran);
        Assert.DoesNotContain("mine", await app.Cards(id));
    }

    [Fact]
    public async Task A_feature_that_starts_over_forgets_what_it_has_read()
    {
        BoardApp app = null!;
        BoardId id = BoardId.New(), from = BoardId.New();
        var ran = 0;
        app = await BoardApp.Start(postgres, ping: new(async (_, _) =>
        {
            if (++ran == 1)
            {
                await app.Commit(async (store, _) =>
                {
                    var (target, source) = ((Board.Open)(await store.Find(id, Token))!, (Board.Open)(await store.Find(from, Token))!);
                    store.Update(source.Arrange(source.Columns[0].Holding(source.Columns[0].Cards[0].Say("new"))));
                    return store.Update(target.Add("theirs"));
                });
            }

            return Result.Ok;
        }));
        await using var _ = app;
        (id, from) = (await app.Open("board"), await app.Open("from", Column.Create(Card.Create("old"))));

        var result = await app.In(services => services.GetRequiredService<CopyFirstCard.Handler>().Handle(new(id, from), Token));
        Assert.True(result.Succeeded, $"{result}");
        Assert.Equal(2, ran);
        Assert.Equal(["theirs", "new"], await app.Cards(id));
    }

    [Fact]
    public async Task A_conflict_with_a_name_is_an_answer_and_not_tried_again()
    {
        var ran = 0;
        await using var app = await BoardApp.Start(postgres, ping: new((_, _) =>
        {
            ran++;
            return Result.Ok;
        }));
        await app.Scalar<object>("ALTER TABLE boards.lockers ADD CONSTRAINT one_label UNIQUE (label)");
        var results = new List<Result>();
        for (var i = 0; i < 2; i++)
        {
            var result = await app.In(services =>
                services.GetRequiredService<RentAgain.Handler>().Handle(new(LockerId.New(), OfficeId.New(), "A"), Token));
            results.Add(result.TryGetValue(out Error? error) ? error : Result.Ok);
        }

        Assert.True(results[0].Succeeded);
        Assert.True(results[1].TryGetValue(out Error? taken));
        Assert.Equal("locker.label_taken", taken.Code);
        Assert.Equal(2, ran);
    }

    private Task<BoardApp> Start(
        Func<string, int, Result> answer, Action<WorkerOptions>? workers = null, Action<IServiceCollection>? replace = null) =>
        BoardApp.Start(
            postgres,
            clock: _clock,
            workers: workers,
            ping: new((by, number) =>
            {
                _asked.Enqueue($"{by} {number}");
                return answer(by, number);
            }),
            replace: services =>
            {
                services.AddHealthChecks().AddRyoiki();
                replace?.Invoke(services);
            });

    private Task Enqueue(BoardApp app, params int[] numbers) => app.Enqueue(jobs =>
    {
        foreach (var number in numbers)
        {
            Ping.Enqueue(jobs, new(number), _clock.GetUtcNow());
        }
    });

    private static async Task Raise(BoardApp app, int number) => Assert.True((await app.Commit((store, _) =>
        Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "ping").Then(board => board.Ping(number)))))).Succeeded);

    private static Task Publish(BoardApp app, AlarmSet set) => app.Commit((store, _) =>
        Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "alarm").Then(board => board.Set(set)))));

    private static async Task RunOnce(BoardApp app, CancellationToken stopping)
    {
        foreach (var pump in app.Services.GetServices<IModulePump>())
        {
            try
            {
                await pump.RunOnce(stopping);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static Task<IReadOnlyList<QueueStatus>> Status(BoardApp app) => app.In<IReadOnlyList<QueueStatus>>(async services =>
    {
        List<QueueStatus> all = [];
        foreach (var pump in services.GetServices<IModulePump>())
        {
            all.Add(await pump.GetStatus(TimeSpan.FromMinutes(5), Token));
        }

        return all;
    });

    private static async Task<(long Never, long Once)> Untouched(BoardApp app) => (
        await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE attempts = 0 AND lease_token IS NULL"),
        await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE attempts = 1 AND lease_token IS NULL"));

    /// <summary>The state of the only row with this name, and why it is in it.</summary>
    private static Task<string> State(BoardApp app, string table, string name) => app.Scalar<string>($"""
        SELECT concat_ws(' ', CASE WHEN dead_at IS NOT NULL THEN 'dead' WHEN done_at IS NULL THEN 'waiting' WHEN failure IS NULL THEN 'done' ELSE 'skipped' END, failure)
        FROM boards.{table} WHERE name = '{name}'
        """);
}
