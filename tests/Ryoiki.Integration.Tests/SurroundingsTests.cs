using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Boards;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>What goes on around handlers and jobs: behaviors, the context that they inherit, and what shows up in traces.</summary>
public sealed class SurroundingsTests(Postgres postgres)
{
    private static readonly Result No = new Error.Unexpected("no");

    private readonly FakeTimeProvider _clock = new(ShopApp.Start);
    private readonly Person _user = new();
    private readonly ConcurrentQueue<string> _notes = new();

    private Func<object?, WorkInfo, Next<Delivery>, IServiceProvider, Task<Delivery>> _around = (_, _, next, _) => next();
    private Func<string, IServiceProvider, Task<Result>> _run = (_, _) => Task.FromResult(Result.Ok);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Behaviors_are_around_the_handler_and_the_commit()
    {
        await using var app = await Start();
        _around = async (message, work, next, _) =>
        {
            var handled = "SELECT count(*) FROM boards.inbox WHERE handler = 'boards.Observe'";
            _notes.Enqueue($"{message is Noticed { Number: 7 }} {work.Name} {work.Attempt} {await app.Scalar<long>(handled)}");
            var delivery = await next();
            _notes.Enqueue($"{delivery is Delivery.Done} {await app.Scalar<long>(handled)}");
            return delivery;
        };
        _run = Noting;
        await Notice(app, 7);
        await app.RunDueWork();
        Assert.Equal(["True boards.Observe 1 0", "in", "observe", "out", "True 1", "overlook"], _notes);
    }

    [Fact]
    public async Task One_behavior_can_be_around_features_and_handlers_and_learns_how_they_ended()
    {
        await using var app = await Start();
        await Notice(app, 1);
        await app.RunDueWork();
        await app.In(services => services.GetRequiredService<LookAround.Handler>().Handle(cancellationToken: Token));
        _run = (_, _) => Task.FromResult(No);
        await Notice(app, 2);
        await app.RunDueWork();
        await app.In(services => services.GetRequiredService<LookAround.Handler>().Handle(cancellationToken: Token));
        Assert.Equal(["in", "out", "in", "out", "in", "failed", "in", "failed"], _notes);
    }

    /// <summary>The event comes again for the one that failed. The other one is done with it, so nothing may be logged, sent or counted twice.</summary>
    [Fact]
    public async Task Nothing_is_around_a_handler_that_is_already_done()
    {
        var fails = true;
        _around = Counting("around");
        _run = (by, _) => Task.FromResult(by == "overlook" && fails ? No : Result.Ok);
        await using var app = await Start();
        await Notice(app, 1);
        await app.RunDueWork();
        fails = false;
        await Later(app);
        Assert.Equal(["in", "out", "around 1"], _notes);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NOT NULL AND attempts = 2"));
    }

    [Fact]
    public async Task A_behavior_learns_that_the_commit_has_failed_and_can_commit_something_of_its_own()
    {
        await using var app = await Start();
        var board = await app.Open("board");
        _run = async (_, _) =>
        {
            await app.Scalar<object>("UPDATE boards.boards SET version = version + 1");
            return Result.Ok;
        };
        _around = async (_, _, next, services) =>
        {
            var delivery = await next();
            _notes.Enqueue($"{delivery}".Contains("conflict", StringComparison.Ordinal) ? "conflict" : $"{delivery}");
            Remind.Enqueue(services.GetRequiredKeyedService<IJobScheduler>("boards"), new("behavior"), _clock.GetUtcNow().AddYears(1));
            Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            return delivery;
        };
        await Watch(app, board);
        await app.RunDueWork();
        Assert.Equal(["conflict"], _notes);
        Assert.Equal([], await app.Cards(board));
        Assert.Equal("""{"What":"behavior"}""", await app.Scalar<string>("SELECT string_agg(args, ' ') FROM boards.jobs WHERE name = 'remind'"), ignoreCase: true);
    }

    /// <summary>What the job had queued before must not be saved with it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_failed_job_has_staged_is_not_saved_by_a_behavior(bool throws)
    {
        await using var app = await Start();
        var board = await app.Open("board");
        _run = (_, _) => throws ? throw new InvalidOperationException("no") : Task.FromResult(No);
        _around = async (_, _, next, services) =>
        {
            try
            {
                return await next();
            }
            catch (InvalidOperationException)
            {
                return new Delivery.Done();
            }
            finally
            {
                Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            }
        };
        await Watch(app, board);
        await app.RunDueWork();
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'remind'"));
        Assert.Equal(throws ? 1L : 0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL"));
    }

    [Fact]
    public async Task A_behavior_can_keep_a_handler_from_running()
    {
        _around = (_, work, next, _) => work.Name == "boards.watch-nothing" ? next() : Task.FromResult<Delivery>(new Delivery.Done { Skipped = "Not today." });
        _run = Noting;
        await using var app = await Start();
        await Notice(app, 1);
        await app.Enqueue(jobs => jobs.Enqueue("watch-nothing", null, _clock.GetUtcNow()));
        await app.RunDueWork();
        Assert.Equal(["overlook", "nothing"], _notes);
        Assert.Equal("Not today.", await app.Scalar<string>("SELECT reason FROM boards.inbox WHERE handler = 'boards.Observe'"));
    }

    /// <summary>Nothing says that the handler is done, so it comes again with the event. A reason says so.</summary>
    [Theory]
    [InlineData(null, 2)]
    [InlineData("Does not matter.", 1)]
    public async Task A_failure_that_a_behavior_hides_is_only_settled_with_a_reason(string? reason, int times)
    {
        _around = async (_, _, next, _) => await next() is Delivery.Done done ? done : new Delivery.Done { Skipped = reason };
        _run = (by, _) =>
        {
            _notes.Enqueue($"{by}:");
            return Task.FromResult(No);
        };
        await using var app = await Start();
        await Notice(app, 1);
        await app.RunDueWork();
        await Later(app);
        Assert.Equal((times, 2), (Said().Count(by => by == "observe:"), Said().Count(by => by == "overlook:")));
    }

    [Fact]
    public async Task Nothing_is_around_a_job_that_has_run_a_short_time_ago()
    {
        _around = Counting("around");
        await using var app = await Start();
        await app.Enqueue(jobs =>
        {
            WatchOnce.Enqueue(jobs, new(1), _clock.GetUtcNow());
            WatchOnce.Enqueue(jobs, new(1), _clock.GetUtcNow());
            WatchOnce.Enqueue(jobs, new(2), _clock.GetUtcNow());
        });
        await app.RunDueWork();
        Assert.Equal(["around 1", "around 1"], _notes);
    }

    [Fact]
    public async Task A_batch_has_everything_around_it_once_and_so_has_each_job_that_runs_alone()
    {
        _around = (message, work, next, _) =>
        {
            _notes.Enqueue($"{work.Name} {string.Join('+', Assert.IsAssignableFrom<IReadOnlyList<WatchMany.Args>>(message).Select(args => args.Number))}");
            return next();
        };
        _run = (by, _) => Task.FromResult(by.Contains('2') ? No : Result.Ok);
        await using var app = await Start(options => options.MaxAttempts = 1);
        await Many(app, 1, 2);
        await app.RunDueWork();
        Assert.Equal(["boards.watch-many 1+2", "boards.watch-many 1", "boards.watch-many 2"], _notes);
    }

    [Fact]
    public async Task Everything_that_a_workflow_does_has_its_behaviors_around_it()
    {
        _around = async (message, work, next, _) =>
        {
            var delivery = await next();
            _notes.Enqueue($"{work.Name} {message?.GetType().Name} {delivery is Delivery.Done}");
            return delivery;
        };
        await using var app = await Start();
        await Tell(app, new VigilBegun(VigilId.New()));
        await app.RunDueWork();
        await Later(app, minutes: 11);
        Assert.Equal("Asleep", await app.Scalar<string>("SELECT state FROM boards.vigils"));
        Assert.Collection(
            _notes,
            begun => Assert.Equal("boards.Vigil VigilBegun True", begun),
            slept => Assert.Matches(@"^boards\.\S+ TimeoutArgs True$", slept));
    }

    /// <summary>The event tells of the job, the job of the feature, and so on, although each runs in a scope of its own.</summary>
    [Fact]
    public async Task What_a_request_knows_goes_along_with_everything_it_causes()
    {
        var customer = Guid.NewGuid();
        await using var app = await Start(options => options.MaxAttempts = 1);
        var board = await app.Open("board");
        _run = async (by, services) =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            _notes.Enqueue($"{by}: {context["tenant"]} {context.CorrelationId} {context.CausedBy<BoardId>()?.Value == customer} {services.GetRequiredService<ICurrentUser>().IsAuthenticated}");
            if (by == "observe")
            {
                context["tenant"] = "green";
                WatchBoard.Enqueue(services.GetRequiredKeyedService<IJobScheduler>("boards"), new(board, "card"), _clock.GetUtcNow());
            }

            await Task.CompletedTask;
            return by == "watch" ? No : Result.Ok;
        };

        await As(customer, () => app.In(services =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            (context["tenant"], context.CorrelationId) = ("blue", "request-1");
            return Notice(services, board);
        }));
        await app.RunDueWork();

        Assert.Equal(
            [
                "overlook: blue request-1 True False",
                "observe: blue request-1 True False",
                "watch: green request-1 True False",
                "watch lost: green request-1 True False",
            ],
            Said().OrderBy(note => note.StartsWith("watch lost", StringComparison.Ordinal) ? 3 : note.StartsWith("watch", StringComparison.Ordinal) ? 2 : note.StartsWith("observe", StringComparison.Ordinal) ? 1 : 0));
    }

    [Fact]
    public async Task What_a_request_knows_also_reaches_a_deadline_and_who_hears_of_a_handler_that_gave_up()
    {
        var customer = Guid.NewGuid();
        _run = (by, services) =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            _notes.Enqueue($"{by}: {context["tenant"]} {context.CausedBy<BoardId>()?.Value == customer}");
            return Task.FromResult(by == "observe" ? No : Result.Ok);
        };
        await using var app = await Start(options => options.MaxAttempts = 1);
        await As(customer, () => app.In(services =>
        {
            services.GetRequiredService<IWorkContext>()["tenant"] = "blue";
            return Tell(services, new VigilBegun(VigilId.New()), new Noticed(BoardId.New(), 1));
        }));
        await app.RunDueWork();
        await Later(app, minutes: 11);
        Assert.Equal(["observe lost: blue True", "observe: blue True", "overlook: blue True", "vigil over: blue True"], Said().Order(StringComparer.Ordinal));
    }

    /// <summary>Otherwise one customer would be blamed for what another one did.</summary>
    [Fact]
    public async Task A_batch_only_knows_what_goes_for_all_of_it()
    {
        Guid[] customers = [Guid.NewGuid(), Guid.NewGuid()];
        _run = (by, services) =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            _notes.Enqueue($"{by}: {context["tenant"]} {context["page"]} {Array.IndexOf(customers, context.CausedBy<BoardId>()?.Value ?? Guid.Empty)}");
            return Task.FromResult(by == "1 2" ? No : Result.Ok);
        };
        await using var app = await Start();
        foreach (var number in new[] { 1, 2 })
        {
            await As(customers[number - 1], () => app.In(services =>
            {
                var context = services.GetRequiredService<IWorkContext>();
                (context["tenant"], context["page"]) = ("blue", $"page {number}");
                WatchMany.Enqueue(services.GetRequiredKeyedService<IJobScheduler>("boards"), new(number), _clock.GetUtcNow());
                return services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
            }));
            _clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        await app.RunDueWork();
        Assert.Equal(["1 2: blue  -1", "1: blue page 1 0", "2: blue page 2 1"], _notes);
    }

    /// <summary>Such as a recurring job, or one that was queued before the upgrade.</summary>
    [Fact]
    public async Task Work_that_nothing_has_caused_keeps_its_own_correlation_when_it_is_tried_again()
    {
        _run = (_, services) =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            _notes.Enqueue($"{context.CorrelationId} {context.CausedBy<BoardId>()}");
            return Task.FromResult(No);
        };
        await using var app = await Start();
        await app.Enqueue(jobs => jobs.Enqueue("watch-nothing", null, _clock.GetUtcNow()));
        await app.Scalar<object>("UPDATE boards.jobs SET context = NULL");
        await app.RunDueWork();
        await Later(app);
        var id = await app.Scalar<Guid>("SELECT id FROM boards.jobs");
        Assert.Equal([$"{id:N} ", $"{id:N} "], _notes);
    }

    [Fact]
    public async Task A_validation_that_asks_services_reports_everything_it_finds()
    {
        await using var app = await Start(watch: new WatchPlan { Note = _notes.Enqueue });
        await As(Guid.NewGuid(), async () =>
        {
            Assert.Equal(["known a", "known b"], Fields(await Invited(app, "known a", "known b")));
            Assert.Equal(["known b"], Fields(await Invited(app, "a", "known b")));
            Assert.Equal("a and b", Assert.IsType<string>(Value(await Invited(app, "a", "b"))));
            Assert.Equal(["name"], Fields(await app.In(services => services.GetRequiredService<InviteOne.Handler>().Handle(new("known"), Token))));
            Assert.Equal("new", Value(await app.In(services => services.GetRequiredService<InviteOne.Handler>().Handle(new("new"), Token))));
            return true;
        });

        // The attribute has a behavior for features as well.
        Assert.Contains("feature Command { First = a, Second = b }", _notes);

        static object? Value(Result<string> result) => result.TryGetValue(out string? value) ? value : null;
    }

    [Fact]
    public async Task A_validation_that_asks_services_answers_over_http()
    {
        await using var server = await DataTests.Server(configure: builder =>
        {
            // Nothing is saved, but whatever is refused gives up its changes first.
            new RyoikiBuilder(builder.Services).UseDatabase((database, _) => database.UseNpgsql());
            builder.Services.AddSingleton(new WatchPlan()).Replace(ServiceDescriptor.Scoped<ICurrentUser>(_ => _user));
        });
        var client = server.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("known a", "known b")).StatusCode);

        _user.Current = Guid.NewGuid();
        var refused = await Post("known a", "known b");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(["known a", "known b"], (await refused.Json()).GetProperty("errors").EnumerateObject().Select(problem => problem.Name));
        Assert.Equal(HttpStatusCode.OK, (await Post("a", "b")).StatusCode);

        Task<HttpResponseMessage> Post(string first, string second) => client.PostAsJsonAsync("/invitations", new { first, second }, Token);
    }

    /// <summary>Otherwise strangers could find out who is on the list.</summary>
    [Fact]
    public async Task A_stranger_does_not_get_as_far_as_a_validation_that_asks_services()
    {
        await using var app = await Start();
        await app.In(async services =>
        {
            var result = await services.GetRequiredService<Invite.Handler>().Handle(new("known a", "b"), Token);
            Assert.True(result.TryGetValue(out Error? error));
            Assert.IsType<Error.Forbidden>(error);
            Assert.False(services.GetRequiredService<GuestList>().WasAsked);
            return true;
        });
    }

    [Fact]
    public async Task Traced_properties_show_up_in_the_trace_of_whatever_handles_the_message()
    {
        ConcurrentQueue<Activity> activities = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Telemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        using var test = new Activity("test").Start();
        await using var app = await Start();
        var board = await app.Open("board");
        var vigil = VigilId.New();
        await Tell(app, new Noticed(board, 7, Volume.High), new Noticed(board, 8), new VigilBegun(vigil));
        await Watch(app, board);
        await Many(app, 1, 2);
        await app.RunDueWork();
        await Invited(app, "stranger", "secret");

        Assert.Equal(
            [
                $"boards boards.noticed: board_id={board.Value} number=7 volume=High",
                $"boards boards.noticed: board_id={board.Value} number=8",
                $"boards boards.vigil_begun: vigil_id={vigil.Value}",
                "boards watch-many: number=1+2",
                $"boards watch: board={board.Value}",
                "boards.Invite: first=stranger",
            ],
            activities.Where(activity => activity.TraceId == test.TraceId).Select(activity => $"{activity.OperationName}: {string.Join(' ', Tags(activity))}")
                .Order(StringComparer.Ordinal));
        Assert.Empty(test.TagObjects);

        static IEnumerable<string> Tags(Activity activity) => activity.TagObjects.Where(tag => tag.Key.StartsWith("ryoiki.message.", StringComparison.Ordinal))
            .Select(tag => $"{tag.Key["ryoiki.message.".Length..]}={(tag.Value is string[] all ? string.Join('+', all) : tag.Value)}");
    }

    private Func<object?, WorkInfo, Next<Delivery>, IServiceProvider, Task<Delivery>> Counting(string name) => async (_, work, next, _) =>
    {
        var delivery = await next();
        _notes.Enqueue($"{name} {work.Attempt}");
        return delivery;
    };

    /// <summary>What the handlers and jobs noted, without what was around them.</summary>
    private IEnumerable<string> Said() => _notes.Where(note => note.Contains(':'));

    private Task<Result> Noting(string by, IServiceProvider services)
    {
        _notes.Enqueue(by);
        return Task.FromResult(Result.Ok);
    }

    private Task<BoardApp> Start(Action<WorkerOptions>? workers = null, WatchPlan? watch = null) => BoardApp.Start(
        postgres, clock: _clock, workers: workers, replace: services => services.Replace(ServiceDescriptor.Scoped<ICurrentUser>(_ => _user)),
        watch: watch ?? new WatchPlan
        {
            Around = (message, work, next, services) => _around(message, work, next, services),
            Run = (by, services) => _run(by, services),
            Note = _notes.Enqueue,
        });

    /// <summary>Only the request itself has a user. What it causes runs elsewhere.</summary>
    private async Task<T> As<T>(Guid user, Func<Task<T>> request)
    {
        _user.Current = user;
        try
        {
            return await request();
        }
        finally
        {
            _user.Current = null;
        }
    }

    private Task<Result<string>> Invited(BoardApp app, string first, string second) =>
        app.In(services => services.GetRequiredService<Invite.Handler>().Handle(new(first, second), Token));

    private static IEnumerable<string> Fields(Result<string> result)
    {
        Assert.True(result.TryGetValue(out Error? error));
        return Assert.IsType<Error.Validation>(error).Violations.Select(violation => violation.Path);
    }

    private async Task Later(BoardApp app, int minutes = 5)
    {
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        await app.RunDueWork();
    }

    private Task Watch(BoardApp app, BoardId board) => app.Enqueue(jobs => WatchBoard.Enqueue(jobs, new(board, "card"), _clock.GetUtcNow()));

    private Task Many(BoardApp app, params int[] numbers) => app.Enqueue(jobs =>
    {
        foreach (var number in numbers)
        {
            WatchMany.Enqueue(jobs, new(number), _clock.GetUtcNow());
        }
    });

    private static Task Notice(BoardApp app, int number) => Tell(app, new Noticed(BoardId.New(), number));

    private static Task<Result> Notice(IServiceProvider services, BoardId board) => Tell(services, new Noticed(board, 1));

    private static Task Tell(BoardApp app, params IEvent[] events) => app.In(services => Tell(services, events));

    private static Task<Result> Tell(IServiceProvider services, params IEvent[] events)
    {
        var store = services.GetRequiredService<IAggregateStore<Board, BoardId>>();
        foreach (var told in events)
        {
            Assert.True(Board.Start(BoardId.New(), "teller", Column.Create()).Then(board => board.Tell(told)) is { } decision && store.Add(decision).Succeeded);
        }

        return services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
    }

    private sealed class Person : ICurrentUser
    {
        public Guid? Current { get; set; }

        public bool IsAuthenticated => Current is not null;

        public TId Id<TId>() where TId : struct, IId<TId> => Current is { } id ? TId.From(id) : throw new AccessDeniedException();

        public bool HasClaim(string type, string value) => false;

        public IReadOnlyList<string> Claims(string type) => [];
    }
}
