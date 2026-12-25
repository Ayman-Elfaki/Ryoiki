using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Looking at what was given up, and dealing with it.</summary>
public sealed class DeadWorkTests(Postgres postgres)
{
    private static readonly DateTimeOffset _start = ShopApp.Start;

    private readonly FakeTimeProvider _clock = new(_start);
    private readonly ConcurrentQueue<string> _asked = new();

    private Func<string, int, Result> _answer = (_, _) => new DomainError("ping.else", "No.");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Everything_about_a_dead_job_is_told()
    {
        await using var app = await Start();
        await Die(app, 7);

        var item = Assert.Single((await List(app, WorkType.Job, new())).Items);
        Assert.Equal(("ping", null, """{"Number":7}""", "ping.else", 1, _start, _start),
            (item.Name, item.Version, item.Payload, item.Kind, item.Attempts, item.CreatedAt, item.DeadAt));
        Assert.Equal("Gave up after 1 attempts. ping.else: No.", item.Failure);
        Assert.Empty((await List(app, WorkType.Event, new() { Name = "ping" })).Items);
    }

    [Fact]
    public async Task Everything_about_a_dead_event_is_told()
    {
        await using var app = await Start();
        await Raise(app, 7);
        await app.RunDueWork();

        var item = Assert.Single((await List(app, WorkType.Event, new() { Name = "boards.pinged" })).Items);
        Assert.Equal((1, """{"Number":7}""", "ping.else"), (item.Version, item.Payload, item.Kind));
        Assert.Contains("boards.SecondEcho", item.Failure);
        Assert.Equal("boards", Assert.Single(app.Services.GetServices<IOperations>()).Module);
    }

    [Fact]
    public async Task Dead_work_can_be_found_by_name_cause_time_and_id()
    {
        await using var app = await Start();
        _answer = (_, number) => number < 3 ? new DomainError("ping.else", "No.") : throw new InvalidOperationException("Odd.");
        await Die(app, 1, 2);
        _clock.Advance(TimeSpan.FromHours(1));
        await Die(app, 3);
        await app.Enqueue(jobs => jobs.Enqueue("unknown", null, _clock.GetUtcNow()));
        await app.RunDueWork();
        var second = (await List(app, WorkType.Job, new())).Items.Single(item => item.Payload == """{"Number":2}""");

        Assert.Equal([3, 2, 1], await Numbers(app, new() { Name = "ping" }));
        Assert.Equal([2, 1], await Numbers(app, new() { Kind = "ping.else" }));
        Assert.Equal([3], await Numbers(app, new() { Name = "ping", Since = _start.AddHours(1) }));
        Assert.Equal([2, 1], await Numbers(app, new() { Until = _start.AddHours(1) }));
        Assert.Equal([2], await Numbers(app, new() { Ids = [second.Id, Guid.NewGuid()] }));
        Assert.Empty(await Numbers(app, new() { Ids = [second.Id], Name = "unknown" }));
        Assert.Empty(await Numbers(app, new() { Ids = [] }));

        // Nobody can say why, but it has to be found as well.
        Assert.Equal("unknown", Assert.Single((await List(app, WorkType.Job, new() { Kind = Failure.Unknown })).Items).Name);
    }

    [Fact]
    public async Task Dead_work_is_shown_in_pages()
    {
        await using var app = await Start();
        await Die(app, 1, 2, 3);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Die(app, 4, 5);

        List<int> all = [];
        Cursor? cursor = null;
        Page<DeadItem> page;
        do
        {
            page = await List(app, WorkType.Job, new() { Name = "ping" }, cursor, size: 2);
            Assert.Equal(5, page.Total);
            all.AddRange(page.Items.Select(Number));
            cursor = page.Next;
        }
        while (cursor is not null);

        Assert.Equal([5, 4, 3, 2, 1], all);
        Assert.Equal([3, 2], (await List(app, WorkType.Job, new() { Name = "ping" }, page.Previous, size: 2)).Items.Select(Number));
        Assert.True((await app.Operations.Dead(WorkType.Job, new(), Value(Cursor.Parse(Cursor.At("other", [], false).Value)), cancellationToken: Token)).TryGetValue(out Error? error));
        Assert.IsType<Error.Validation>(error);
    }

    [Fact]
    public async Task Failures_with_the_same_cause_are_one_group()
    {
        await using var app = await Start();
        _answer = (_, number) => number == 9 ? throw new InvalidOperationException($"{Guid.NewGuid()}") : new DomainError("ping.else", $"{number}");
        await Die(app, 1, 2);
        _clock.Advance(TimeSpan.FromHours(1));
        await Die(app, 3, 9);
        await app.Enqueue(jobs => jobs.Enqueue("unknown", null, _clock.GetUtcNow()));
        await app.RunDueWork();

        // From before there was such a column.
        await app.Scalar<object>("UPDATE boards.jobs SET failure_kind = NULL WHERE name = 'unknown'");

        var groups = Value(await app.Operations.DeadGroups(WorkType.Job, new(), Token));
        Assert.Equal(new DeadGroup("ping", "ping.else", 3, _start, _start.AddHours(1)), groups[0]);
        Assert.StartsWith("InvalidOperationException at Ryoiki.Integration.Tests.DeadWorkTests.", groups[1].Kind);
        Assert.Equal(new DeadGroup("unknown", "gave_up", 1, _start.AddHours(1), _start.AddHours(1)), groups[2]);

        foreach (var group in groups)
        {
            Assert.Equal(group.Count, (await List(app, WorkType.Job, new() { Name = group.Name, Kind = group.Kind })).Items.Count);
        }

        Assert.Equal(2, Assert.Single(Value(await app.Operations.DeadGroups(WorkType.Job, new() { Until = _start.AddMinutes(1) }, Token))).Count);
    }

    [Fact]
    public async Task What_is_tried_again_gets_all_its_attempts()
    {
        await using var app = await Start(workers => workers.MaxAttempts = 2);
        await Enqueue(app, 1, 2);
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();
        Assert.Equal([2, 1], await Numbers(app, new()));
        _asked.Clear();

        Assert.Equal(2, Value(await app.Operations.Retry(WorkType.Job, new DeadFilter { Name = "ping" }, Token)));
        Assert.Equal(0, Value(await app.Operations.Retry(WorkType.Job, new DeadFilter { Name = "ping" }, Token)));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE attempts = 0 AND dead_at IS NULL AND failure IS NULL AND failure_kind IS NULL"));
        await app.RunDueWork();
        Assert.Empty(await Numbers(app, new()));
        _answer = (_, number) => number == 1 ? Result.Ok : new DomainError("ping.else", "No.");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();

        Assert.Equal(["job 1", "job 1", "job 2", "job 2"], _asked.Order());
        Assert.Equal([2], await Numbers(app, new()));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping' AND done_at IS NOT NULL AND failure IS NULL"));
    }

    [Fact]
    public async Task Only_the_handlers_that_gave_an_event_up_get_it_again()
    {
        await using var app = await Start();
        _answer = (by, _) => by == "second" ? new DomainError("ping.else", "No.") : Result.Ok;
        await Raise(app, 7);
        await app.RunDueWork();
        Assert.Equal(["echo 7", "second 7"], _asked.Order());
        _asked.Clear();
        _answer = (_, _) => Result.Ok;

        Assert.Equal(1, Value(await app.Operations.Retry(WorkType.Event, new DeadFilter { Name = "boards.pinged" }, Token)));
        await app.RunDueWork();
        Assert.Equal(["second 7"], _asked);
        Assert.Empty((await List(app, WorkType.Event, new())).Items);
    }

    [Fact]
    public async Task What_is_given_up_again_says_so_again()
    {
        await using var app = await Start();
        await Die(app, 7);
        Assert.Equal(1, Value(await app.Operations.Retry(WorkType.Job, new DeadFilter { Name = "ping" }, Token)));
        await app.RunDueWork();
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE name = 'boards.ping_lost'"));
    }

    [Fact]
    public async Task Discarded_work_is_gone_and_the_rest_stays()
    {
        await using var app = await Start();
        await Die(app, 1, 2);
        await Raise(app, 7);
        await app.RunDueWork();
        await Enqueue(app, 3);
        var first = (await List(app, WorkType.Job, new())).Items.Single(item => Number(item) == 1);

        Assert.Equal(1, Value(await app.Operations.Discard(WorkType.Job, new() { Ids = [first.Id] }, Token)));
        Assert.Equal(0, Value(await app.Operations.Discard(WorkType.Job, new() { Ids = [first.Id] }, Token)));
        Assert.Equal([2], await Numbers(app, new()));

        // What is not dead is never meant, whatever the filter says.
        Assert.Equal(1, Value(await app.Operations.Discard(WorkType.Job, new() { Until = DateTimeOffset.MaxValue }, Token)));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping' AND dead_at IS NULL"));
        Assert.Single((await List(app, WorkType.Event, new() { Name = "boards.pinged" })).Items);
    }

    [Fact]
    public async Task Nothing_is_changed_for_someone_who_does_not_say_what_is_meant()
    {
        await using var app = await Start();
        await Die(app, 1);
        Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Job, new DeadFilter(), Token)));
        Assert.IsType<Error.Validation>(Error(await app.Operations.Discard(WorkType.Job, new(), Token)));
        Assert.Equal(0, Value(await app.Operations.Retry(WorkType.Job, new DeadFilter { Ids = [] }, Token)));
        Assert.Equal(0, Value(await app.Operations.Discard(WorkType.Job, new() { Ids = [] }, Token)));
        Assert.IsType<Error.Validation>(Error(await app.Operations.Dead(WorkType.Job, new() { Name = "\0" }, cancellationToken: Token)));
        Assert.IsType<Error.Validation>(Error(await app.Operations.Discard(WorkType.Job, new() { Kind = "\0" }, Token)));
        Assert.Equal([1], await Numbers(app, new()));
    }

    [Fact]
    public async Task Arguments_can_be_corrected()
    {
        await using var app = await Start();
        await app.Enqueue(jobs => Greet.Enqueue(jobs, new(Value(Greeting.Parse("hello")), 1, "note"), _clock.GetUtcNow()));
        await app.RunDueWork();
        var id = Assert.Single((await List(app, WorkType.Job, new())).Items).Id;
        _asked.Clear();
        _answer = (_, _) => Result.Ok;

        // Stored as if the application had written it, also where a value tidies up what it gets.
        Assert.True((await app.Operations.Retry(WorkType.Job, id, """{ "Times": 2, "Text": "  bye " }""", Token)).Succeeded);
        Assert.Equal("""{"Text":"bye","Times":2,"Note":null}""", await app.Scalar<string>("SELECT args FROM boards.jobs WHERE name = 'greet'"));
        await app.RunDueWork();
        Assert.Equal(["greet bye  2"], _asked);
        Assert.IsType<Error.NotFound>(Error(await app.Operations.Retry(WorkType.Job, id, """{ "Times": 2, "Text": "bye" }""", Token)));
    }

    [Theory]
    [InlineData("""{ "Times": 2, "Text": "far too long for it" }""")]
    [InlineData("""{ "Times": 2, "Text": " " }""")]
    [InlineData("""{ "Times": 2, "Text": "bye", "Nota": "typing error" }""")]
    [InlineData("""{ "Times": 2, "Times": 3, "Text": "bye" }""")]
    [InlineData("""{ "Times": "two", "Text": "bye" }""")]
    [InlineData("""{ "Text": "bye" }""")]
    [InlineData("""{ "Times": 2, "Text": null }""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("")]
    public async Task Arguments_that_do_not_fit_are_refused(string payload)
    {
        await using var app = await Start();
        await app.Enqueue(jobs => Greet.Enqueue(jobs, new(Value(Greeting.Parse("hello")), 1), _clock.GetUtcNow()));
        await app.RunDueWork();
        var before = Assert.Single((await List(app, WorkType.Job, new())).Items);

        var refused = Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Job, before.Id, payload, Token)));
        Assert.Equal("payload", Assert.Single(refused.Violations).Path);
        Assert.Equal(before, Assert.Single((await List(app, WorkType.Job, new())).Items));
    }

    [Fact]
    public async Task What_nobody_here_can_read_cannot_be_changed()
    {
        await using var app = await Start();
        await app.Enqueue(jobs =>
        {
            jobs.Enqueue("unknown", null, _clock.GetUtcNow());
            jobs.Enqueue("sweep", null, _clock.GetUtcNow());
        });
        await app.Scalar<object>("UPDATE boards.jobs SET dead_at = now()");
        foreach (var item in (await List(app, WorkType.Job, new())).Items)
        {
            Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Job, item.Id, "{}", Token)));
        }

        Assert.Equal(2, (await List(app, WorkType.Job, new())).Items.Count);
        Assert.IsType<Error.NotFound>(Error(await app.Operations.Retry(WorkType.Job, Guid.NewGuid(), "{}", Token)));
    }

    [Fact]
    public async Task The_data_of_an_event_can_be_corrected_for_whoever_still_needs_it()
    {
        await using var app = await Start();
        _answer = (by, _) => by == "second" ? new DomainError("ping.else", "No.") : Result.Ok;
        await Raise(app, 7);
        await app.RunDueWork();
        var id = Assert.Single((await List(app, WorkType.Event, new())).Items).Id;
        _asked.Clear();
        _answer = (_, _) => Result.Ok;

        Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Event, id, """{"Numbr":8}""", Token)));
        Assert.True((await app.Operations.Retry(WorkType.Event, id, """{"Number":8}""", Token)).Succeeded);
        await app.RunDueWork();
        Assert.Equal(["second 8"], _asked);
    }

    [Fact]
    public async Task The_events_and_timeouts_of_a_workflow_can_be_corrected()
    {
        await using var app = await Start();
        var (alarm, other) = (AlarmId.New(), AlarmId.New());
        await app.Commit((store, _) => Task.FromResult<object>(
            store.Add(Board.Start(BoardId.New(), "alarm").Then(board => board.Set(new(alarm, false))))));
        await app.RunDueWork();
        await app.Scalar<object>("UPDATE boards.jobs SET dead_at = now()");
        await app.Scalar<object>("UPDATE boards.outbox SET dead_at = now(), done_at = NULL WHERE name = 'boards.alarm_set'");

        var timeout = Assert.Single((await List(app, WorkType.Job, new())).Items);
        Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Job, timeout.Id, """{"Id":"none"}""", Token)));

        // It would be another time on every server.
        const string at = """{ "Id": "0199a000-0000-7000-8000-000000000001", "StateVersion": 1, "At": "2027-01-01T12:00:00" }""";
        Assert.Equal(CheckedTimes.NeedsOffset, Assert.Single(Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Job, timeout.Id, at, Token))).Violations).Message);
        Assert.True((await app.Operations.Retry(WorkType.Job, timeout.Id, timeout.Payload!, Token)).Succeeded);

        var set = Assert.Single((await List(app, WorkType.Event, new() { Name = "boards.alarm_set" })).Items);
        Assert.IsType<Error.Validation>(Error(await app.Operations.Retry(WorkType.Event, set.Id, set.Payload!.Replace($"{alarm}", $"{Guid.Empty}", StringComparison.Ordinal), Token)));
        Assert.True((await app.Operations.Retry(WorkType.Event, set.Id, set.Payload!.Replace($"{alarm}", $"{other}", StringComparison.Ordinal), Token)).Succeeded);
        Assert.Equal(1L, await app.Scalar<long>($"SELECT count(*) FROM boards.outbox WHERE payload LIKE '%{other}%' AND dead_at IS NULL"));
    }

    [Fact]
    public async Task Dead_work_is_kept_until_its_time_is_over()
    {
        await using var app = await Start(workers => workers.KeepDead = TimeSpan.FromDays(1));
        await Die(app, 1);
        await Raise(app, 1);
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromHours(23));
        await Die(app, 2);
        Assert.Equal([2, 1], await Numbers(app, new()));

        _clock.Advance(TimeSpan.FromHours(2));
        await app.RunDueWork();
        Assert.Equal([2], await Numbers(app, new()));
        Assert.Empty((await List(app, WorkType.Event, new() { Name = "boards.pinged" })).Items);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RyoikiBuilder(new ServiceCollection()).ConfigureWorkers(workers => workers.KeepDead = TimeSpan.Zero));
    }

    [Fact]
    public async Task Nothing_dead_is_deleted_without_being_asked()
    {
        await using var app = await Start(workers => workers.KeepDone = TimeSpan.FromHours(1));
        await Die(app, 1);
        _clock.Advance(TimeSpan.FromDays(4000));
        await app.RunDueWork();
        Assert.Equal([1], await Numbers(app, new()));
    }

    /// <summary>The deletion has chosen its rows, and only then someone wants one of them to be tried again.</summary>
    [Fact]
    public async Task What_is_tried_again_at_the_last_moment_is_not_deleted()
    {
        var pause = new BeforeDelete();
        await using var app = await Start(workers => workers.KeepDead = TimeSpan.FromDays(1), options => options.AddInterceptors(pause));
        await Die(app, 1, 2);
        _answer = (_, _) => Result.Ok;
        _clock.Advance(TimeSpan.FromDays(2));
        pause.Then = async () => Assert.Equal(1, Value(await app.Operations.Retry(WorkType.Job, 
            new DeadFilter { Ids = [(await List(app, WorkType.Job, new())).Items.Single(item => Number(item) == 1).Id] }, Token)));

        await app.RunDueWork();
        Assert.Null(pause.Then);
        await app.RunDueWork();
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping' AND done_at IS NOT NULL"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'ping'"));
    }

    [Fact]
    public async Task Two_people_who_try_the_same_again_make_it_run_once()
    {
        await using var app = await Start();
        var numbers = Enumerable.Range(1, 20).ToArray();
        await Die(app, numbers);
        _asked.Clear();
        _answer = (_, _) => Result.Ok;

        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () => Value(await app.Operations.Retry(WorkType.Job, new DeadFilter { Name = "ping" }, Token)))));
        Assert.Equal(20, counts.Sum());
        await app.RunDueWork();
        Assert.Equal(numbers, _asked.Select(asked => int.Parse(asked.Split(' ')[1], null)).Order());
    }

    [Fact]
    public async Task Metrics_tell_how_much_is_waiting_and_dead()
    {
        // Other tests in this process may count queues of the same names, so this one is recognized by its numbers.
        var seen = new ConcurrentDictionary<(string, string?, int), bool>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == Telemetry.Name && instrument.Name.StartsWith("ryoiki.queue.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
            seen[(instrument.Name, $"{tags[0].Value}.{tags[1].Value}", value)] = true);
        listener.Start();

        // Far enough apart that the workers do not touch anything before it is counted.
        await using var app = await Start(workers => workers.PollInterval = TimeSpan.FromDays(1));
        await Enqueue(app, [.. Enumerable.Range(1, 41)]);
        await app.Scalar<object>("UPDATE boards.jobs SET dead_at = now() WHERE args::json->>'Number' <= '37' AND length(args::json->>'Number') = 2");
        var gauges = app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Single(service => service.GetType().Name == "QueueGauges");
        app.Services.GetRequiredService<WorkerOptions>().Enabled = true;
        await gauges.StartAsync(Token);
        try
        {
            var dead = (int)await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL");
            Assert.Equal(28, dead);
            for (var i = 0; i < 200 && !(seen.ContainsKey(("ryoiki.queue.dead", "boards.jobs", 28)) && seen.ContainsKey(("ryoiki.queue.waiting", "boards.jobs", 13))); i++)
            {
                await Task.Delay(50, Token);
            }

            Assert.Contains(("ryoiki.queue.dead", "boards.jobs", 28), seen.Keys);
            Assert.Contains(("ryoiki.queue.waiting", "boards.jobs", 13), seen.Keys);
        }
        finally
        {
            await gauges.StopAsync(CancellationToken.None);
        }
    }

    private Task<BoardApp> Start(Action<WorkerOptions>? workers = null, Action<DbContextOptionsBuilder>? options = null) => BoardApp.Start(
        postgres,
        options: options,
        clock: _clock,
        workers: all =>
        {
            all.MaxAttempts = 1;
            workers?.Invoke(all);
        },
        ping: new((by, number) =>
        {
            _asked.Enqueue($"{by} {number}");
            return _answer(by, number);
        }));

    private Task Enqueue(BoardApp app, params int[] numbers) => app.Enqueue(jobs =>
    {
        foreach (var number in numbers)
        {
            Ping.Enqueue(jobs, new(number), _clock.GetUtcNow());
        }
    });

    private async Task Die(BoardApp app, params int[] numbers)
    {
        await Enqueue(app, numbers);
        await app.RunDueWork();
    }

    private static async Task Raise(BoardApp app, int number) => Assert.True((await app.Commit((store, _) =>
        Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "ping").Then(board => board.Ping(number)))))).Succeeded);

    private static async Task<Page<DeadItem>> List(BoardApp app, WorkType type, DeadFilter filter, Cursor? cursor = null, int size = 100) =>
        Value(await app.Operations.Dead(type, filter, cursor, size, withTotal: true, Token));

    private static async Task<IEnumerable<int>> Numbers(BoardApp app, DeadFilter filter) => (await List(app, WorkType.Job, filter)).Items.Select(Number);

    private static int Number(DeadItem item) => int.Parse(item.Payload!.Split(':')[1].TrimEnd('}'), null);

    private static T Value<T>(Result<T> result) where T : notnull =>
        result.TryGetValue(out T? value) ? value : throw new InvalidOperationException($"{result}");

    private static Error Error<T>(Result<T> result) where T : notnull =>
        result.TryGetValue(out Error? error) ? error : throw new InvalidOperationException($"{result}");

    private static Error Error(Result result) => Error(result.AsResult());
}

/// <summary>Lets something happen between choosing the dead rows to delete and deleting them.</summary>
file sealed class BeforeDelete : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
{
    public Func<Task>? Then { get; set; }

    public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
        System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Then is { } then && command.CommandText.StartsWith("DELETE", StringComparison.Ordinal) && command.CommandText.Contains("jobs", StringComparison.Ordinal))
        {
            Then = null;
            await then();
        }

        return result;
    }
}
