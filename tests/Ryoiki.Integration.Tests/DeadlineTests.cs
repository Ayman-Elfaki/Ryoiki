using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Ryoiki.Integration.Tests;

using Store = IWorkflowStore<Booking, BookingId>;

/// <summary>Workflows that wait until a time of their own.</summary>
public sealed class DeadlineTests(Postgres postgres)
{
    private static readonly DateTimeOffset _start = ShopApp.Start;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_deadline_of_a_state_runs_at_its_time()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        var id = await Book(app, _start.AddHours(3));

        Assert.Equal("Held 0", await At(app, clock, _start.AddHours(2).AddSeconds(-1), id));
        Assert.Equal("Held 1", await At(app, clock, _start.AddHours(2), id));
        Assert.Equal("Held 1", await At(app, clock, _start.AddHours(3).AddSeconds(-1), id));
        Assert.Equal("Lapsed", await At(app, clock, _start.AddHours(3), id));
        Assert.Equal("Lapsed", await At(app, clock, _start.AddHours(26), id));
        Assert.Equal("Forgotten", await At(app, clock, _start.AddHours(27), id));
    }

    [Fact]
    public async Task Only_the_latest_deadline_counts()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        var (later, sooner, never) = (await Book(app, _start.AddHours(3)), await Book(app, _start.AddHours(9)), await Book(app, _start.AddHours(3)));
        await Change(app, later, held => held.Until(_start.AddHours(6)));
        await Change(app, sooner, held => held.Until(_start.AddHours(3)));
        await Change(app, never, held => held.Until(null));

        Assert.Equal("Held 0", await At(app, clock, _start.AddHours(4), later));
        Assert.Equal("Lapsed", await State(app, sooner));
        Assert.Equal("Held 0", await State(app, never));

        await Change(app, never, held => held.Until(_start.AddHours(7)));
        Assert.Equal("Lapsed", await At(app, clock, _start.AddHours(6), later));
        Assert.Equal("Held 1", await State(app, never));
        Assert.Equal("Lapsed", await At(app, clock, _start.AddHours(7), never));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL OR failure IS NOT NULL"));
    }

    /// <summary>The database keeps microseconds and UTC, but .NET counts in tenths of that, in any time zone.</summary>
    [Fact]
    public async Task A_deadline_is_the_same_after_it_was_stored()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        var time = new DateTimeOffset(_start.AddHours(3).AddTicks(12_345_678).UtcDateTime).ToOffset(TimeSpan.FromHours(2));
        var id = await Book(app, time);
        Assert.Equal(2L, await Jobs());

        await Change(app, id, held => held.Note());
        await Change(app, id, held => held.Until(time));
        Assert.Equal(2L, await Jobs());

        Assert.Equal("Lapsed", await At(app, clock, _start.AddHours(4), id));

        Task<long> Jobs() => app.Scalar<long>("SELECT count(*) FROM boards.jobs");
    }

    [Fact]
    public async Task What_was_queued_before_the_method_had_a_deadline_still_runs()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        var id = await Book(app, _start.AddHours(3));
        Assert.Equal(1, await app.Scalar<int>(
            $$"""
            WITH queued AS (
                UPDATE boards.jobs SET due_at = created_at, args = '{"Id":"{{id}}","StateVersion":1}' WHERE name = 'Booking.Held.Warn' RETURNING 1)
            SELECT count(*)::int FROM queued
            """));

        Assert.Equal("Held 1", await At(app, clock, _start, id));
    }

    private static async Task<BookingId> Book(BoardApp app, DateTimeOffset? expiresAt)
    {
        var id = BookingId.New();
        await Commit(app, store => Task.FromResult(store.Add(Booking.Begin(new(id, expiresAt))).Succeeded));
        return id;
    }

    private static Task Change(BoardApp app, BookingId id, Func<Booking.Held, Decision<Booking.Held>> change) => Commit(app, async store =>
        store.Update(change(Assert.IsType<Booking.Held>(await store.Find(id, Token)))).Succeeded);

    private static Task Commit(BoardApp app, Func<Store, Task<bool>> work) => app.In(async services =>
    {
        Assert.True(await work(services.GetRequiredService<Store>()));
        var result = await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        Assert.True(result.Succeeded);
        return result;
    });

    /// <summary>Runs what is due at this time, and says where the booking is then.</summary>
    private static async Task<string> At(BoardApp app, FakeTimeProvider clock, DateTimeOffset time, BookingId id)
    {
        clock.SetUtcNow(time);
        await app.RunDueWork();
        return await State(app, id);
    }

    private static Task<string> State(BoardApp app, BookingId id) =>
        app.Scalar<string>($"SELECT concat_ws(' ', state, warnings) FROM boards.bookings WHERE id = '{id}'");
}
