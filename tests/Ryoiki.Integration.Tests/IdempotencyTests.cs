using System.Text.Json;
using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>A client that does not know what became of its request sends it again.</summary>
public sealed class IdempotencyTests(Postgres postgres)
{
    private const string Key = "Idempotency-Key";
    private const string Other = "0199a000-0000-7000-8000-00000000000b";
    private const string Count = "SELECT count(*) FROM boards.tickets";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_repeated_request_gets_the_first_answer_and_does_nothing()
    {
        await using var app = await HttpBoards.Start(postgres);
        var first = await Buy(app, "one");
        var again = await Buy(app, "one");
        var next = await Buy(app, "two");

        Assert.Equal((200, 200, 200), (first.Status, again.Status, next.Status));
        Assert.Equal((first.Body, first["Content-Type"]), (again.Body, again["Content-Type"]));
        Assert.NotEqual(first.Body, next.Body);
        Assert.Equal(2L, await app.Scalar<long>(Count));
    }

    [Fact]
    public async Task What_the_first_request_has_changed_does_not_matter_to_the_second()
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = Id(await Buy(app, "one"));

        Assert.Equal((204, ""), Short(await Use(app, id, "a")));
        Assert.Equal((204, ""), Short(await Use(app, id, "a")));
        Assert.Equal(409, (await Use(app, id, "b")).Status);
        Assert.Equal(2L, await app.Scalar<long>("SELECT version FROM boards.tickets"));
    }

    [Fact]
    public async Task Every_kind_of_answer_can_be_repeated()
    {
        await using var app = await HttpBoards.Start(postgres);
        await Same("/tickets/pairs", new { One = "a", Other = "b" });
        await Same("/tickets/draws", new { Most = 1 });
        Assert.Equal(2L, await app.Scalar<long>(Count));

        async Task Same(string path, object body)
        {
            var first = await app.Send(HttpMethod.Post, path, body, headers: [Key, "k"]);
            Assert.Equal((200, true), (first.Status, first.Body.Length > 10));
            Assert.Equal(Short(first), Short(await app.Send(HttpMethod.Post, path, body, headers: [Key, "k"])));
        }
    }

    [Fact]
    public async Task A_key_that_was_used_for_another_request_is_refused()
    {
        await using var app = await HttpBoards.Start(postgres);
        var (one, two) = (Id(await Buy(app, "one")), Id(await Buy(app, "two")));

        await Refused(await Buy(app, "one", title: "other"));
        await Refused(await app.Send(HttpMethod.Post, "/tickets?row=2", new { Title = "one" }, headers: [Key, "one"]));
        Assert.Equal(204, (await Use(app, one, "use")).Status);
        await Refused(await Use(app, two, "use"));
        Assert.Equal("one:Used, two:Open", await app.Scalar<string>("SELECT string_agg(title || ':' || state, ', ' ORDER BY title) FROM boards.tickets"));

        static Task Refused(Answer answer)
        {
            Assert.Equal((422, "idempotency.key_reused"), (answer.Status, answer.Code));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_request_without_a_key_is_refused_with_everything_else_that_is_wrong()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.All(
            [await app.Send(HttpMethod.Post, "/tickets", "{}"), await app.Send(HttpMethod.Post, "/tickets", "{}", headers: [Key, " "])],
            answer => Assert.Equal((400, true, "Is required."), (answer.Status, answer.Problem(Key)?.StartsWith("Is required.", StringComparison.Ordinal) == true, answer.Problem("title"))));

        var twice = await app.Send(HttpMethod.Post, "/tickets", new { Title = "one" }, headers: [Key, "a", Key, "b"]);
        Assert.Equal((400, "Is given more than once."), (twice.Status, twice.Problem(Key)));
        Assert.Equal(0L, await app.Scalar<long>(Count));
    }

    [Fact]
    public async Task What_fails_does_not_use_up_the_key()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.Equal(422, (await Buy(app, "one", title: "sold out")).Status);
        Assert.Equal(422, (await app.Send(HttpMethod.Post, "/tickets/draws", new { Most = 0 }, headers: [Key, "k"])).Status);
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.work_keys"));

        app.Paused = () => throw new InvalidOperationException("Broken.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Buy(app, "one"));
        app.Paused = () => Task.CompletedTask;
        Assert.Equal(200, (await Buy(app, "one")).Status);
    }

    [Fact]
    public async Task A_key_belongs_to_a_caller_and_a_feature()
    {
        await using var app = await HttpBoards.Start(postgres);
        var mine = await Buy(app, "one");
        var yours = await Buy(app, "one", Other);
        Assert.NotEqual(mine.Body, yours.Body);
        Assert.Equal(204, (await Use(app, Id(mine), "one")).Status);
        Assert.Equal(2L, await app.Scalar<long>(Count));
    }

    /// <summary>Machines often have a name instead of an ID.</summary>
    [Fact]
    public async Task Callers_that_cannot_be_told_apart_have_no_keys()
    {
        await using var app = await HttpBoards.Start(postgres);
        var (one, other) = (await Buy(app, "k", "sub:robot-1"), await Buy(app, "k", "client_id:robot-1"));
        Assert.Equal((200, 200), (one.Status, other.Status));
        Assert.NotEqual(one.Body, other.Body);
        Assert.Equal(one.Body, (await Buy(app, "k", "sub:robot-1")).Body);

        Assert.Equal(403, (await Buy(app, "k", "role:admin")).Status);
        Assert.Equal(403, (await Buy(app, "k", null)).Status);
        Assert.Equal(2L, await app.Scalar<long>(Count));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("change")]
    [InlineData("start over")]
    public async Task Of_two_at_the_same_moment_one_acts_and_both_get_its_answer(string what)
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = what == "create" ? "" : Id(await Buy(app, "first"));
        var (waiting, both) = (2, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        app.Paused = () =>
        {
            // One that starts over does not wait again.
            if (Interlocked.Decrement(ref waiting) == 0)
            {
                both.SetResult();
            }

            return both.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        };

        var answers = await Task.WhenAll(Send(), Send());
        Assert.Equal(Short(answers[0]), Short(answers[1]));
        Assert.Equal(what == "create" ? 200 : 204, answers[0].Status);
        Assert.Equal(0, waiting);
        Assert.Equal(what == "create" ? "1 1" : "1 2", await app.Scalar<string>("SELECT count(*) || ' ' || max(version) FROM boards.tickets"));

        Task<Answer> Send() => what switch
        {
            "create" => Buy(app, "k"),
            "change" => Use(app, id, "k"),
            _ => app.Send(HttpMethod.Delete, $"/tickets/{id}", headers: [Key, "k"]),
        };
    }

    [Fact]
    public async Task A_key_is_new_again_after_its_time()
    {
        var clock = new FakeTimeProvider(ShopApp.Start);
        await using var app = await HttpBoards.Start(postgres, clock);
        var first = await Buy(app, "k");
        Assert.Equal(204, (await Use(app, Id(first), "k")).Status);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(409, (await Use(app, Id(first), "k")).Status);
        Assert.Equal(first.Body, (await Buy(app, "k")).Body);

        clock.Advance(TimeSpan.FromHours(22));
        Assert.NotEqual(first.Body, (await Buy(app, "k")).Body);
        Assert.Equal(2L, await app.Scalar<long>(Count));
    }

    [Fact]
    public async Task An_answer_that_got_lost_in_the_database_is_the_first_one()
    {
        var faults = new DurabilityTests.Faults();
        await using var app = await HttpBoards.Start(postgres, options: options => options.AddInterceptors(faults), npgsql: npgsql => npgsql.EnableRetryOnFailure());
        faults.LoseNextCommit = true;
        var first = await Buy(app, "k");
        Assert.Equal((200, false), (first.Status, faults.LoseNextCommit));
        Assert.Equal(first.Body, (await Buy(app, "k")).Body);
        Assert.Equal(1L, await app.Scalar<long>(Count));
    }

    /// <summary>Without a retry in the database the client does not learn that it was saved. That is what the key is for.</summary>
    [Fact]
    public async Task A_client_that_saw_an_error_although_it_was_saved_can_ask_again()
    {
        var faults = new DurabilityTests.Faults();
        await using var app = await HttpBoards.Start(postgres, options: options => options.AddInterceptors(faults));
        var id = Id(await Buy(app, "k"));
        faults.LoseNextCommit = true;
        await Assert.ThrowsAnyAsync<Exception>(() => Use(app, id, "k"));
        Assert.Equal(204, (await Use(app, id, "k")).Status);
        Assert.Equal(2L, await app.Scalar<long>("SELECT version FROM boards.tickets"));
    }

    [Fact]
    public async Task An_answer_that_a_release_can_no_longer_read_is_not_made_up()
    {
        await using var app = await HttpBoards.Start(postgres);
        await Buy(app, "k");
        await app.Scalar<object>("UPDATE boards.work_keys SET value = '{}'");
        var answer = await Buy(app, "k");
        Assert.Equal((409, "idempotency.response_lost"), (answer.Status, answer.Code));
        Assert.Equal(1L, await app.Scalar<long>(Count));
    }

    [Fact]
    public async Task Code_that_calls_the_feature_needs_no_key()
    {
        await using var app = await HttpBoards.Start(postgres, services: services => services.AddScoped<ICurrentUser, Someone>());
        await using var scope = app.Services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<BuyTicket.Handler>();
        Assert.True((await handler.Handle(new("one"), Token)).Succeeded);
        Assert.True((await handler.Handle(new("one"), Token)).Succeeded);
        Assert.Equal("2 0", await app.Scalar<string>("SELECT (SELECT count(*) FROM boards.tickets) || ' ' || (SELECT count(*) FROM boards.work_keys)"));
    }

    [Fact]
    public async Task The_document_asks_for_the_key()
    {
        await using var app = await HttpBoards.Start(postgres, openApi: true);
        var paths = (await app.Send(HttpMethod.Get, "/openapi/v1.json")).Json.GetProperty("paths");
        var key = Assert.Single(paths.GetProperty("/tickets").GetProperty("post").GetProperty("parameters").EnumerateArray());
        Assert.Equal((Key, "header", true), (key.GetProperty("name").GetString(), key.GetProperty("in").GetString(), key.GetProperty("required").GetBoolean()));
    }

    private static Task<Answer> Buy(HttpBoards app, string key, string? user = "0199a000-0000-7000-8000-00000000000a", string? title = null) =>
        app.Send(HttpMethod.Post, "/tickets", new { Title = title ?? key }, user, Key, key);

    private static Task<Answer> Use(HttpBoards app, string id, string key) => app.Send(HttpMethod.Post, $"/tickets/{id}/use", headers: [Key, key]);

    private static string Id(Answer answer) => answer.Json.GetProperty("id").GetString()!;

    private static (int Status, string Body) Short(Answer answer) => (answer.Status, answer.Body);

    private sealed class Someone : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public TId Id<TId>() where TId : struct, IId<TId> => throw new AccessDeniedException();

        public bool HasClaim(string type, string value) => false;

        public IReadOnlyList<string> Claims(string type) => [];
    }
}
