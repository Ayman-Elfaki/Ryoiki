using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>What is marked with [Secret] does not outlive the work that needs it.</summary>
public sealed class SecretTests(Postgres postgres)
{
    private const string Token = "s3cr3t-t0ken";

    private readonly FakeTimeProvider _clock = new(ShopApp.Start);
    private readonly List<string> _sent = [];

    /// <summary>What is returned or thrown contains the secret, as messages of failures often do.</summary>
    private Func<string, Result> _outcome = _ => Result.Ok;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static Result Refused(string token) => new DomainError("invitation.refused", $"Nobody knows '{token}'.");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_arrives_and_is_gone_when_the_work_is_done(bool isEvent)
    {
        await using var app = await Start();
        await Send(app, isEvent, 1);

        // Until then it has to be somewhere, but not in what is shown to people.
        Assert.Equal([$"{Table(isEvent)}.secret"], await Traces(app));
        await app.RunDueWork();
        Assert.Equal([$"1:{Token}"], _sent);
        Assert.Empty(await Traces(app));
        Assert.Equal("removed", await app.Scalar<string>($"SELECT secret FROM boards.{Table(isEvent)}"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task It_is_still_there_for_another_attempt_and_no_failure_repeats_it(bool isEvent, bool throws)
    {
        _outcome = token => throws ? throw new InvalidOperationException($"No {token}.") : Refused(token);
        await using var app = await Start();
        await Send(app, isEvent, 1);
        await app.RunDueWork();
        Assert.Equal([$"{Table(isEvent)}.secret"], await Traces(app));
        var failure = await app.Scalar<string>($"SELECT failure FROM boards.{Table(isEvent)}");
        Assert.Contains(throws ? "InvalidOperationException: The message is left out" : "invitation.refused: The message is left out", failure, StringComparison.Ordinal);
        Assert.StartsWith(throws ? "InvalidOperationException at " : "invitation.refused", await app.Scalar<string>($"SELECT failure_kind FROM boards.{Table(isEvent)}"), StringComparison.Ordinal);

        _outcome = _ => Result.Ok;
        _clock.Advance(TimeSpan.FromHours(1));
        await app.RunDueWork();
        Assert.Equal([$"1:{Token}", $"1:{Token}"], _sent);
        Assert.Empty(await Traces(app));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task It_is_gone_when_the_work_was_given_up(bool isEvent, bool throws)
    {
        _outcome = token => throws ? throw new InvalidOperationException($"No {token}.") : Refused(token);
        await using var app = await Start(attempts: 2);
        await Send(app, isEvent, 1);
        await app.Services.RunUntil(_clock.GetUtcNow().AddDays(1), _clock.SetUtcNow, Cancelled);
        Assert.Equal(2, _sent.Count);
        Assert.Empty(await Traces(app));

        // The one that gave up could still read it, but does not get the message either.
        var lost = await app.Scalar<string>("SELECT payload FROM boards.outbox WHERE name = 'boards.invitation-lost'");
        Assert.Contains($"\"Length\":{Token.Length}", lost, StringComparison.Ordinal);
        Assert.Contains("The message is left out", lost, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dead_work_needs_a_new_one_to_be_tried_again(bool isEvent)
    {
        _outcome = Refused;
        await using var app = await Start(attempts: 1);
        await Send(app, isEvent, 1);
        await Send(app, isEvent, 2);
        await app.RunDueWork();
        _outcome = _ => Result.Ok;
        _sent.Clear();

        var dead = app.Services.GetServices<IDeadWork>().Single(work => work.Type == (isEvent ? WorkType.Event : WorkType.Job));
        var page = Assert.IsType<Page<DeadItem>>((await dead.List(new(), null, 10, false, Cancelled)).Value);
        Assert.All(page.Items, item => Assert.True(item.LacksSecret));
        Assert.All(page.Items, item => Assert.DoesNotContain("Token", item.Payload, StringComparison.Ordinal));
        var first = page.Items.Single(item => item.Payload!.Contains("\"Number\":1", StringComparison.Ordinal));

        var all = Assert.IsType<Error.Validation>((await dead.Retry(new DeadFilter { Until = _clock.GetUtcNow().AddDays(1) }, Cancelled)).Value);
        Assert.Contains("[Secret]", $"{all.Violations[0].Message}", StringComparison.Ordinal);
        var without = Assert.IsType<Error.Validation>((await dead.Retry(first.Id, isEvent ? """{"Number":1}""" : """{"Number":1,"Token":"x"}""", Cancelled)).Value);
        Assert.Contains(isEvent ? "Token" : "Lacks Pin", without.Violations[0].Message, StringComparison.Ordinal);
        await app.RunDueWork();
        Assert.Empty(_sent);

        Assert.True((await dead.Retry(first.Id, isEvent ? """{"Number":3,"Token":"another-t0ken"}""" : """{"Number":3,"Token":"another-t0ken","Pin":null}""", Cancelled)).Succeeded);
        Assert.DoesNotContain("another", await app.Scalar<string>($"SELECT string_agg({(isEvent ? "payload" : "args")}, ' ') FROM boards.{Table(isEvent)}"), StringComparison.Ordinal);
        await app.RunDueWork();
        Assert.Equal(["3:another-t0ken"], _sent);
        Assert.Empty(await Traces(app, "another-t0ken"));
    }

    [Fact]
    public async Task Of_several_only_those_that_lost_one_stay_dead()
    {
        _outcome = Refused;
        await using var app = await Start(attempts: 1);
        await Send(app, false, 1);
        await app.Enqueue(jobs => jobs.Enqueue("nobody", new { Text = "?" }, _clock.GetUtcNow()));
        await app.RunDueWork();
        var dead = app.Services.GetServices<IDeadWork>().Single(work => work.Type == WorkType.Job);
        Assert.Equal(1, (await dead.Retry(new DeadFilter { Until = _clock.GetUtcNow().AddDays(1) }, Cancelled)).Value);
        Assert.Equal("deliver", await app.Scalar<string>("SELECT string_agg(name, ',') FROM boards.jobs WHERE dead_at IS NOT NULL"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Who_brings_it_back_by_hand_is_told_what_is_missing(bool isEvent)
    {
        _outcome = Refused;
        await using var app = await Start(attempts: 1);
        await Send(app, isEvent, 1);
        await app.RunDueWork();
        await app.Scalar<object>($"UPDATE boards.{Table(isEvent)} SET dead_at = NULL, attempts = 0 WHERE secret IS NOT NULL");
        await app.RunDueWork();
        Assert.Single(_sent);
        Assert.Equal("secret_removed", await app.Scalar<string>($"SELECT failure_kind FROM boards.{Table(isEvent)} WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task It_is_gone_when_a_job_does_not_have_to_run_any_more()
    {
        await using var app = await Start();
        await Send(app, false, 1);
        await Send(app, false, 1);
        await Send(app, false, 2, expires: true);
        await Send(app, false, 3);
        await app.Enqueue(jobs => DeliverInvitation.Cancel(jobs, 3));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await app.RunDueWork();
        Assert.Equal([$"1:{Token}"], _sent);
        Assert.Equal("cancelled,expired,replaced", await app.Scalar<string>("SELECT string_agg(failure_kind, ',' ORDER BY failure_kind) FROM boards.jobs"));
        Assert.Empty(await Traces(app));
    }

    [Fact]
    public async Task One_that_is_moved_keeps_it()
    {
        await using var app = await Start();
        await Send(app, false, 1);
        await app.Enqueue(jobs => DeliverInvitation.Reschedule(jobs, 1, _clock.GetUtcNow().AddHours(1)));
        await app.RunDueWork();
        Assert.Empty(_sent);
        _clock.Advance(TimeSpan.FromHours(1));
        await app.RunDueWork();
        Assert.Equal([$"1:{Token}"], _sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batches_treat_it_the_same_way(bool fails)
    {
        _outcome = token => fails ? throw new InvalidOperationException($"No {token}.") : Result.Ok;
        await using var app = await Start(attempts: 1);
        await app.Enqueue(jobs =>
        {
            for (var i = 0; i < 3; i++)
            {
                DeliverAll.Enqueue(jobs, new(i, Token), _clock.GetUtcNow());
            }
        });
        await app.RunDueWork();
        Assert.Equal(fails ? [3, 1, 1, 1] : [3], _sent.Select(sent => sent[0] - '0'));
        Assert.Equal($"3:{Token} {Token} {Token}", _sent[0]);
        Assert.Empty(await Traces(app));
    }

    [Fact]
    public async Task Tests_and_transports_see_it()
    {
        var transport = new Listening();
        await using var app = await Start(replace: services => services.AddSingleton<IEventTransport>(transport));
        var work = await app.Services.Track(() => Send(app, true, 1), cancellationToken: Cancelled);
        Assert.Equal(Token, Assert.Single(work.EventsOf<Invited>()).Token);
        Assert.True(transport.Last!.HasSecret);
        Assert.Equal(Token, transport.Last.Read<Invited>().Token);
    }

    [Fact]
    public void Everything_else_is_written_as_before()
    {
        var opened = new Opened(1, 2);
        Assert.Equal((System.Text.Json.JsonSerializer.Serialize(opened, StoredJson.Options), null), Secrets.Write(opened));
        var (data, secret) = Secrets.Write(new DeliverInvitation.Args(1, "<ü>\"", null));
        Assert.Equal("""{"Number":1}""", data);
        Assert.Equal(new DeliverInvitation.Args(1, "<ü>\"", null), System.Text.Json.JsonSerializer.Deserialize<DeliverInvitation.Args>(Secrets.Join(data, secret), StoredJson.Options));
        Assert.Equal("""{"Number":1,"Token":"x"}""", Secrets.Join("""{"Number":1,"Token":"x"}""", null));
        Assert.Throws<InvalidOperationException>(() => Secrets.Join(data, Secrets.Removed));
    }

    private Task<BoardApp> Start(int attempts = 5, Action<IServiceCollection>? replace = null) => BoardApp.Start(
        postgres, clock: _clock, workers: options => (options.Jitter, options.MaxAttempts) = (0, attempts), replace: replace,
        invitation: new((number, token) =>
        {
            _sent.Add($"{number}:{token}");
            return Task.FromResult(_outcome(token));
        }));

    private async Task Send(BoardApp app, bool isEvent, int number, bool expires = false)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        if (isEvent)
        {
            Assert.True((await app.Commit((store, _) => Task.FromResult<object>(
                store.Add(Board.Start(BoardId.New(), "secrets").Then(open => open.Tell(new Invited(number, Token))))))).Succeeded);
            return;
        }

        var now = _clock.GetUtcNow();
        await app.Enqueue(jobs =>
        {
            if (expires)
            {
                jobs.Enqueue("deliver", new DeliverInvitation.Args(number, Token), now, $"{number}", now.AddSeconds(1));
            }
            else
            {
                DeliverInvitation.Enqueue(jobs, new(number, Token), now);
            }
        });
    }

    private static string Table(bool isEvent) => isEvent ? "outbox" : "jobs";

    /// <summary>Every column of every table that contains it.</summary>
    private static async Task<IReadOnlyList<string>> Traces(BoardApp app, string secret = Token)
    {
        var columns = (await app.Scalar<string>(
            "SELECT string_agg(table_name || '.' || column_name, ',' ORDER BY table_name, column_name) FROM information_schema.columns WHERE table_schema = 'boards'")).Split(',');
        Assert.Contains("inbox.reason", columns);
        var found = new List<string>();
        foreach (var column in columns)
        {
            var (table, name) = (column.Split('.')[0], column.Split('.')[1]);
            if (await app.Scalar<long>($"SELECT count(*) FROM boards.\"{table}\" WHERE \"{name}\"::text LIKE '%{secret}%'") > 0)
            {
                found.Add(column);
            }
        }

        return found;
    }

    /// <summary>A transport that only looks at what passes.</summary>
    private sealed class Listening : IEventTransport
    {
        public EventEnvelope? Last { get; private set; }

        public Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            Last = envelope;
            return Task.FromResult<Delivery>(new Delivery.Done());
        }
    }
}
