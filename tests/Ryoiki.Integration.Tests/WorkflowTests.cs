using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

using Store = IWorkflowStore<Parcel, ParcelId>;

/// <summary>What a workflow does with events it cannot use, what it remembers, and how long it stays.</summary>
public sealed class WorkflowTests(Postgres postgres)
{
    private readonly FakeTimeProvider _clock = new(ShopApp.Start);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_without_a_workflow_is_ignored_if_the_handler_says_so()
    {
        await using var app = await Start();
        var id = ParcelId.New();

        var work = await app.Services.Track(() => Tell(app, new ParcelScanned(id, "Cairo")), cancellationToken: Token);
        Assert.Equal($"boards.Parcel: There is no Parcel {id} for boards.parcel_scanned.", Reason(Assert.Single(work.Events)));
        Assert.Equal($"Skipped There is no Parcel {id} for boards.parcel_scanned.", await Inbox(app));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NOT NULL AND attempts = 1"));

        // It is over, also when the workflow starts afterwards.
        await Tell(app, new ParcelSent(id));
        await app.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal("Travelling", await State(app, id));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.parcel_stops"));
    }

    [Fact]
    public async Task An_event_without_a_workflow_waits_for_it_otherwise()
    {
        await using var app = await Start();
        var id = ParcelId.New();
        await Tell(app, new ParcelDelivered(id));
        await app.RunDueWork();
        await Tell(app, new ParcelSent(id));

        await app.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal("Delivered", await State(app, id));
    }

    [Fact]
    public async Task An_event_that_is_too_late_is_ignored_if_the_handler_says_so_and_dead_otherwise()
    {
        await using var app = await Start();
        var id = await Send(app);
        await Tell(app, new ParcelDelivered(id));
        await app.RunDueWork();

        var work = await app.Services.Track(async () =>
        {
            await Tell(app, new ParcelScanned(id, "Cairo"));
            await Tell(app, new ParcelDelivered(id));
        }, allowFailures: true, Token);
        Assert.Equal("boards.Parcel: Parcel.Delivered does not handle boards.parcel_scanned any more.", Reason(work.Events.Single(one => one.Name == "boards.parcel_scanned")));
        var dead = Assert.IsType<Delivery.Dead>(work.Events.Single(one => one.Name == "boards.parcel_delivered").Outcome);
        Assert.Equal("boards.Parcel: Parcel.Delivered does not handle boards.parcel_delivered.", dead.Reason);
        Assert.Equal("Delivered", await State(app, id));
    }

    [Fact]
    public async Task An_event_that_is_too_early_waits_even_if_late_ones_are_ignored()
    {
        await using var app = await Start();
        var id = await Send(app);
        await Tell(app, new ParcelSigned(id));
        await app.RunDueWork();
        Assert.Equal("Travelling", await State(app, id));

        await Tell(app, new ParcelDelivered(id));
        await app.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal("Signed", await State(app, id));
    }

    [Fact]
    public async Task What_was_ignored_stays_ignored_while_another_handler_tries_the_event_again()
    {
        var notes = 0;
        await using var app = await Start(replace: services => services.ReplaceHandler("boards.NoteScan", (_, _) =>
            ++notes == 1 ? throw new InvalidOperationException("No pen.") : Task.CompletedTask));
        var id = ParcelId.New();
        await Tell(app, new ParcelScanned(id, "Cairo"));
        await app.RunDueWork();
        await Send(app, id);

        await app.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal(2, notes);
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.parcel_stops"));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NULL"));
    }

    [Fact]
    public async Task Ignoring_is_no_reason_to_worry()
    {
        var log = new Log();
        await using var app = await Start(replace: services => services.AddLogging(logging => logging.AddProvider(log)));
        await Tell(app, new ParcelScanned(ParcelId.New(), "Cairo"));
        await app.RunDueWork();
        Assert.Contains(log.Lines, line => line.StartsWith("Information", StringComparison.Ordinal) && line.Contains("There is no Parcel", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.StartsWith("Warning", StringComparison.Ordinal) || line.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_step_is_remembered_with_its_cause()
    {
        await using var app = await Start();
        var (signed, lost) = (await Send(app), await Send(app));
        _clock.Advance(TimeSpan.FromHours(1));
        await Tell(app, new ParcelScanned(signed, "Cairo"));
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromHours(1));
        await Tell(app, new ParcelDelivered(signed));
        await app.RunDueWork();
        await Tell(app, new ParcelSigned(signed));
        await app.RunDueWork();
        await app.Services.RunUntil(ShopApp.Start.AddDays(7), _clock.SetUtcNow, Token);

        Assert.Equal(
            [
                "- > Travelling by boards.parcel_sent after 00:00:00",
                "Travelling > Travelling by boards.parcel_scanned after 01:00:00",
                "Travelling > Delivered by boards.parcel_delivered after 02:00:00",
                "Delivered > Signed by boards.parcel_signed after 02:00:00",
            ],
            await History(app, signed));
        Assert.Equal(
            ["- > Travelling by boards.parcel_sent after 00:00:00", "Travelling > Lost by Parcel.Travelling.Lose after 7.00:00:00"],
            await History(app, lost));
    }

    [Fact]
    public async Task Steps_that_no_event_has_led_to_are_remembered_as_well()
    {
        await using var app = await Start();
        var id = ParcelId.New();
        await Commit(app, store =>
        {
            // Two steps in one commit.
            var travelling = store.Add(Parcel.Begin(new(id)));
            Assert.True(travelling.TryGetValue(out Parcel.Travelling? parcel));
            Assert.True(store.Update(parcel.Scan(new(id, "Cairo"))).Succeeded);
            return Task.CompletedTask;
        });
        Assert.Equal(["- > Travelling by - after 00:00:00", "Travelling > Travelling by - after 00:00:00"], await History(app, id));
    }

    [Fact]
    public async Task Only_steps_that_were_taken_are_remembered()
    {
        await using var app = await Start();
        var id = await Send(app);

        // Refused by the workflow, and then refused by the database, because someone else was faster.
        await Tell(app, new ParcelScanned(id, ""));
        await app.RunDueWork();
        await app.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var parcel = Assert.IsType<Parcel.Travelling>(await store.Find(id, Token));
            Assert.True(store.Update(parcel.Scan(new(id, "Cairo"))).Succeeded);
            await Commit(app, async other =>
                Assert.True(other.Update(Assert.IsType<Parcel.Travelling>(await other.Find(id, Token)).Scan(new(id, "Giza"))).Succeeded));
            Assert.False((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            return true;
        });

        Assert.Equal(2, (await History(app, id)).Count);
        Assert.Equal("Giza", await app.Scalar<string>("SELECT string_agg(place, ',') FROM boards.parcel_stops"));
    }

    [Fact]
    public async Task A_workflow_is_deleted_some_time_after_its_end_with_all_that_belongs_to_it()
    {
        await using var app = await Start();
        var (signed, going, later) = (await Send(app), await Send(app), await Send(app));
        await Tell(app, new ParcelScanned(signed, "Cairo"));
        await Tell(app, new ParcelScanned(going, "Giza"));
        await app.RunDueWork();
        await Tell(app, new ParcelDelivered(going));
        await app.RunDueWork();
        await Finish(app, signed);
        await app.Services.RunUntil(_clock.GetUtcNow().AddDays(1), _clock.SetUtcNow, Token);
        await Finish(app, later);

        await app.Services.RunUntil(ShopApp.Start.AddDays(30).AddMinutes(-2), _clock.SetUtcNow, Token);
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.parcels"));

        await app.Services.RunUntil(ShopApp.Start.AddDays(30).AddMinutes(2), _clock.SetUtcNow, Token);
        Assert.Null(await State(app, signed));
        Assert.Equal("Delivered", await State(app, going));
        Assert.Equal("Signed", await State(app, later));
        Assert.Empty(await History(app, signed));
        Assert.Equal(6L, await app.Scalar<long>("SELECT count(*) FROM boards.parcel_history"));
        Assert.Equal("Giza", await app.Scalar<string>("SELECT string_agg(place, ',') FROM boards.parcel_stops"));

        // However long it takes, one that goes on is not deleted.
        await app.Services.RunUntil(ShopApp.Start.AddDays(400), _clock.SetUtcNow, Token);
        Assert.Equal("Delivered", await State(app, going));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.parcels"));
    }

    [Fact]
    public async Task What_comes_for_a_deleted_workflow_is_ignored()
    {
        await using var app = await Start();
        var id = await Send(app);
        await Finish(app, id);
        await app.Services.RunUntil(ShopApp.Start.AddDays(31), _clock.SetUtcNow, Token);
        Assert.Null(await State(app, id));

        var work = await app.Services.Track(() => Tell(app, new ParcelSigned(id)), cancellationToken: Token);
        Assert.Contains("There is no Parcel", Reason(Assert.Single(work.Events)), StringComparison.Ordinal);
    }

    /// <summary>The database cannot wait a week, so the old timeout is one whose time has come only after the new workflow has started.</summary>
    [Fact]
    public async Task A_workflow_that_starts_again_is_not_bothered_by_what_the_old_one_left_behind()
    {
        await using var app = await Start();
        var id = await Send(app);
        await Finish(app, id);
        await app.Scalar<int>("UPDATE boards.jobs SET due_at = due_at + interval '30 days' WHERE name = 'Parcel.Travelling.Lose'");
        await app.Services.RunUntil(ShopApp.Start.AddDays(31), _clock.SetUtcNow, Token);
        Assert.Null(await State(app, id));

        await Send(app, id);
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'Parcel.Travelling.Lose' AND done_at IS NULL"));
        await app.Services.RunUntil(ShopApp.Start.AddDays(37.5), _clock.SetUtcNow, Token);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'Parcel.Travelling.Lose' AND done_at IS NULL"));
        Assert.Equal("Travelling", await State(app, id));

        await app.Services.RunUntil(ShopApp.Start.AddDays(38.5), _clock.SetUtcNow, Token);
        Assert.Equal("Lost", await State(app, id));
        Assert.Equal(["- > Travelling by boards.parcel_sent after 31.00:00:00", "Travelling > Lost by Parcel.Travelling.Lose after 38.00:00:00"], await History(app, id));
    }

    /// <summary>They have ended before the workflow got a <c>KeepEnded</c>, or in a state that others led out of then.</summary>
    [Fact]
    public async Task The_time_of_workflows_that_ended_earlier_begins_when_they_are_first_seen()
    {
        await using var app = await Start();
        var (ended, going) = (await Send(app), await Send(app));
        await Finish(app, ended);
        await app.Scalar<int>("UPDATE boards.parcels SET ended_at = NULL");
        await app.Scalar<int>($"UPDATE boards.parcels SET ended_at = now() - interval '900 years', state = 'Delivered' WHERE id = '{going}'");
        _clock.Advance(TimeSpan.FromDays(100));
        await app.RunDueWork();
        Assert.Equal(_clock.GetUtcNow(), new(await app.Scalar<DateTime>($"SELECT ended_at FROM boards.parcels WHERE id = '{ended}'")));

        await app.Services.RunUntil(_clock.GetUtcNow().AddDays(29), _clock.SetUtcNow, Token);
        Assert.Equal("Signed", await State(app, ended));
        await app.Services.RunUntil(_clock.GetUtcNow().AddDays(2), _clock.SetUtcNow, Token);
        Assert.Null(await State(app, ended));
        Assert.Equal("Delivered", await State(app, going));
    }

    /// <summary>There may be very many when a workflow gets its <c>KeepEnded</c>, so they are taken in turns.</summary>
    [Fact]
    public async Task Any_number_of_workflows_may_have_ended_earlier()
    {
        await using var app = await Start();
        await app.Scalar<int>("INSERT INTO boards.parcels (id, state, version, state_version) SELECT gen_random_uuid(), 'Signed', 3, n FROM generate_series(1, 2100) n");
        var host = app.Services.GetRequiredService<OutboxDispatcher<BoardsDb>>();
        foreach (var left in new[] { 1100L, 100L, 0L, 0L })
        {
            await host.RunOnce(Token);
            Assert.Equal(left, await app.Scalar<long>("SELECT count(*) FROM boards.parcels WHERE ended_at IS NULL"));
        }

        _clock.Advance(TimeSpan.FromDays(31));
        foreach (var left in new[] { 1100L, 100L, 0L })
        {
            await host.RunOnce(Token);
            Assert.Equal(left, await app.Scalar<long>("SELECT count(*) FROM boards.parcels"));
        }
    }

    [Fact]
    public async Task What_is_around_a_workflow_sees_that_an_event_was_ignored()
    {
        var seen = new List<Delivery>();
        await using var app = await BoardApp.Start(postgres, clock: _clock, watch: new WatchPlan
        {
            Around = async (_, _, next, _) =>
            {
                seen.Add(await next());
                return seen[^1];
            },
        });
        await Send(app);
        await Tell(app, new ParcelScanned(ParcelId.New(), "Cairo"));
        await app.RunDueWork();
        Assert.Null(Assert.IsType<Delivery.Done>(seen[0]).Skipped);
        Assert.True(Assert.IsType<Delivery.Done>(seen[1]) is { Skipped: not null, IsExpected: true });
    }

    /// <summary>A filter says what a request may see. The cleaning belongs to no request.</summary>
    [Fact]
    public async Task A_filter_does_not_keep_workflows_from_being_deleted()
    {
        await using var app = await Start(replace: services => services.AddScoped(_ => new OfficeScope { Office = OfficeId.New() }));
        await app.Scalar<int>($"INSERT INTO boards.parcels (id, state, version, state_version, ended_at, office) VALUES ('{Guid.NewGuid()}', 'Signed', 1, 1, '2000-01-01Z', '{Guid.NewGuid()}')");
        await app.RunDueWork();
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.parcels"));
    }

    /// <summary>More than one batch each, while others still arrive.</summary>
    [Fact]
    public async Task Hosts_that_clean_at_the_same_time_delete_everything_once_and_nothing_else()
    {
        var log = new Log();
        await using var app = await Start(replace: services => services.AddLogging(logging => logging.AddProvider(log)));
        await app.Scalar<int>("""
            INSERT INTO boards.parcels (id, state, version, state_version, ended_at)
                SELECT gen_random_uuid(), CASE WHEN n % 10 = 0 THEN 'Delivered' ELSE 'Signed' END, 1, 1, CASE WHEN n % 10 > 1 THEN timestamptz '2000-01-01Z' + n * interval '1 minute' END
                FROM generate_series(1, 2500) n;
            INSERT INTO boards.parcel_history (workflow_id, version, to_state, at) SELECT id, v, 'Signed', now() FROM boards.parcels, generate_series(1, 2) v;
            INSERT INTO boards.parcel_stops (id, parent_id, position, place) SELECT gen_random_uuid(), id, 0, 'Cairo' FROM boards.parcels;
            """);
        var hosts = Enumerable.Range(0, 4).Select(_ => ActivatorUtilities.CreateInstance<OutboxDispatcher<BoardsDb>>(app.Services)).ToList();
        var sent = ParcelId.New();
        await Task.WhenAll(hosts.Select(host => Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                await host.RunOnce(Token);
            }
        })).Append(Tell(app, new ParcelSent(sent))));
        await app.RunDueWork();

        // Those that end now have their whole time before them.
        Assert.Equal(250L, await app.Scalar<long>("SELECT count(*) FROM boards.parcels WHERE state = 'Delivered'"));
        Assert.Equal(250L, await app.Scalar<long>("SELECT count(*) FROM boards.parcels WHERE state = 'Signed' AND ended_at IS NOT NULL"));
        Assert.Equal("Travelling", await State(app, sent));
        Assert.Equal(1001L, await app.Scalar<long>("SELECT count(*) FROM boards.parcel_history"));
        Assert.Equal(500L, await app.Scalar<long>("SELECT count(*) FROM boards.parcel_stops"));

        // Only when a lock is used for the first time ever, two may add it.
        Assert.DoesNotContain(log.Lines, line => line.StartsWith("Error", StringComparison.Ordinal) && !line.Contains("work_locks", StringComparison.Ordinal));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.work_locks WHERE scope = '*cleaning' AND key = 'outbox' AND lease_until IS NULL"));
        Assert.Equal(2000, log.Lines.Where(line => line.Contains("KeepEnded", StringComparison.Ordinal)).Sum(line => int.Parse(line.Split(' ')[1], null)));
    }

    [Fact]
    public async Task Other_workflows_have_no_history_and_no_end()
    {
        await using var app = await Start();
        Assert.Equal("parcel_history", await app.Scalar<string>("SELECT string_agg(table_name, ',') FROM information_schema.tables WHERE table_schema = 'boards' AND table_name LIKE '%history'"));
        Assert.Equal("parcels", await app.Scalar<string>("SELECT string_agg(table_name, ',') FROM information_schema.columns WHERE table_schema = 'boards' AND column_name = 'ended_at'"));
    }

    private Task<BoardApp> Start(Action<IServiceCollection>? replace = null) => BoardApp.Start(postgres, clock: _clock, replace: replace);

    private static async Task<ParcelId> Send(BoardApp app, ParcelId? again = null)
    {
        var id = again ?? ParcelId.New();
        await Tell(app, new ParcelSent(id));
        await app.RunDueWork();
        Assert.Equal("Travelling", await State(app, id));
        return id;
    }

    private static async Task Finish(BoardApp app, ParcelId id)
    {
        await Tell(app, new ParcelDelivered(id));
        await app.RunDueWork();
        await Tell(app, new ParcelSigned(id));
        await app.RunDueWork();
        Assert.Equal("Signed", await State(app, id));
    }

    private static async Task Tell(BoardApp app, IEvent news) => Assert.True((await app.Commit((store, _) =>
        Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "news").Then(board => board.Tell(news)))))).Succeeded);

    private static Task Commit(BoardApp app, Func<Store, Task> work) => app.In(async services =>
    {
        await work(services.GetRequiredService<Store>());
        var result = await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        Assert.True(result.Succeeded, $"{result}");
        return result;
    });

    private static Task<string?> State(BoardApp app, ParcelId id) => app.Scalar<string?>($"SELECT state FROM boards.parcels WHERE id = '{id}'");

    /// <summary>As a query of the module reads it.</summary>
    private static Task<List<string>> History(BoardApp app, ParcelId id) => app.In(async services =>
        (await services.GetRequiredService<BoardsDb.Reads>().ParcelHistory.Where(step => step.WorkflowId == id).OrderBy(step => step.Version).ToListAsync(Token))
            .ConvertAll(step => $"{step.FromState ?? "-"} > {step.ToState} by {step.Trigger ?? "-"} after {step.At - ShopApp.Start}"));

    private static Task<string> Inbox(BoardApp app) =>
        app.Scalar<string>("SELECT string_agg(outcome || ' ' || reason, ';') FROM boards.inbox WHERE handler = 'boards.Parcel'");

    private static string Reason(WorkAttempt work) => Assert.IsType<Delivery.Done>(work.Outcome).Skipped!;

    private sealed class Log : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");

        public void Dispose()
        {
        }
    }
}
