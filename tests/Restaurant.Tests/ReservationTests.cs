using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Restaurant.Floor.Contracts;
using Restaurant.Reservations.Contracts;
using Ryoiki.Testing;

namespace Restaurant.Tests;

/// <summary>What a guest does, and what happens if they do nothing.</summary>
public sealed class ReservationTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Both have seen that the first table is free before either of them has saved anything. The gate makes sure of that, because two requests
    /// that are merely sent together usually miss each other.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task Two_guests_who_are_equally_fast_never_get_the_same_table(int tables)
    {
        var gate = new Gate(2);
        await using var app = await postgres.Open(services => gate.Guard(services));
        for (var i = 1; i <= tables; i++)
        {
            await app.Table($"T{i}", 2);
        }

        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        gate.Close();
        var answers = await Task.WhenAll(alice.TryBook(App.At(19)), bob.TryBook(App.At(19)));

        Assert.True(gate.WasReached);
        Assert.Equal(tables, answers.Count(answer => answer.StatusCode == HttpStatusCode.Created));
        Assert.Equal((long)tables, await app.Scalar<long>("SELECT count(DISTINCT \"table\") FROM reservations.reservations"));
        foreach (var refused in answers.Where(answer => answer.StatusCode != HttpStatusCode.Created))
        {
            await refused.ShouldBe(HttpStatusCode.UnprocessableEntity, "restaurant.full");
        }
    }

    [Fact]
    public async Task A_table_can_be_booked_back_to_back_and_again_after_a_cancellation()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        var first = await alice.Book(App.At(17));
        await bob.Book(App.At(19));

        await (await bob.TryBook(App.At(18))).ShouldBe(HttpStatusCode.UnprocessableEntity, "restaurant.full");
        (await alice.Do(first, "cancel")).EnsureSuccessStatusCode();
        await bob.Hold(App.At(17));

        // Those that are over do not get in the way of each other either.
        (await alice.Do(await alice.Hold(App.At(17, day: 1)), "cancel")).EnsureSuccessStatusCode();
        (await alice.Do(await alice.Hold(App.At(17, day: 1)), "cancel")).EnsureSuccessStatusCode();
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM reservations.reservations WHERE state = 'Released'"));
    }

    [Fact]
    public async Task Only_a_time_at_which_the_restaurant_is_open_can_be_booked()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        foreach (var time in new[] { App.At(16, 30), App.At(21, 30), App.At(19, 10), App.Start.AddHours(-1), App.At(19).AddDays(-1) })
        {
            await (await alice.TryBook(time)).ShouldBe(HttpStatusCode.BadRequest, "validation");
        }

        await alice.Book(App.At(19));
        var times = (await (await app.Stranger().GetAsync("/times?evening=2027-01-01&party=2", Token)).Read()).GetProperty("times").EnumerateArray()
            .Where(time => time.GetProperty("isFree").GetBoolean()).Select(time => time.GetProperty("startsAt").GetDateTimeOffset());
        Assert.Equal([App.At(17), App.At(21)], times);
    }

    [Fact]
    public async Task Whoever_does_not_confirm_loses_the_table()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Hold(App.At(19));

        await app.Until(App.Start.AddMinutes(14));
        Assert.Equal("Held", await app.State(id));
        await app.Until(App.Start.AddMinutes(15).AddSeconds(1));
        Assert.Equal("Released", await app.State(id));
        Assert.Equal("Lapsed", (await alice.Reservation()).GetProperty("reason").GetString());
        Assert.Contains("went to someone else", (await alice.Messages())[0]);
        Assert.Equal("Over", await app.Scalar<string>("SELECT state FROM reservations.attendances"));
        Assert.Equal("", await app.Failures());
    }

    [Fact]
    public async Task A_guest_who_confirms_in_the_last_second_keeps_the_table()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Hold(App.At(19));
        await app.Settle();

        // The deadline and the confirmation are both waiting for the worker now.
        app.Clock.SetUtcNow(App.Start.AddMinutes(15).AddSeconds(-1));
        (await alice.Do(id, "confirm")).EnsureSuccessStatusCode();
        app.Clock.SetUtcNow(App.Start.AddMinutes(20));
        await app.Settle();

        Assert.Equal("Confirmed", await app.State(id));
        Assert.Equal("Expecting", await app.Scalar<string>("SELECT state FROM reservations.attendances"));
        Assert.Equal("", await app.Failures());
    }

    [Fact]
    public async Task Confirming_too_late_is_refused_even_if_the_worker_is_late_as_well()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Hold(App.At(19));
        await app.Settle();

        app.Clock.SetUtcNow(App.Start.AddMinutes(15).AddSeconds(1));
        await (await alice.Do(id, "confirm")).ShouldBe(HttpStatusCode.UnprocessableEntity, "reservation.hold_over");
        await app.Settle();
        Assert.Equal("Released", await app.State(id));
        Assert.Equal("", await app.Failures());
    }

    /// <summary>The event that the hold is over comes after the guest has confirmed. It has nothing to do any more, and must not be tried forever.</summary>
    [Fact]
    public async Task A_deadline_that_loses_the_race_is_skipped()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19));
        await app.Settle();

        var work = await app.Services.Track(async () => await app.Scalar<int>(
            $$"""
            INSERT INTO reservations.outbox (id, name, event_version, payload, created_at, due_at, attempts)
            VALUES (gen_random_uuid(), 'reservations.hold-expired', 1, '{"ReservationId":"{{id}}"}', now() - interval '30 years', '2027-01-01', 0)
            """), cancellationToken: Token);
        Assert.Single(work.Events);
        Assert.Equal("Confirmed", await app.State(id));
        Assert.Equal("", await app.Failures());
    }

    [Fact]
    public async Task Guests_who_do_not_come_lose_the_table_and_after_three_times_their_welcome()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        for (var day = 0; day < 3; day++)
        {
            await alice.Book(App.At(19, day: day));
            await app.Until(App.At(19, 14, day));
            Assert.Equal(day, (await Profile()).GetProperty("missed").GetInt32());
            await app.Until(App.At(19, 15, day));
        }

        Assert.False((await Profile()).GetProperty("isWelcome").GetBoolean());
        await (await alice.TryBook(App.At(19, day: 3))).ShouldBe(HttpStatusCode.UnprocessableEntity, "guest.barred");

        (await app.Staff().PostAsync($"/guests/{(await Profile()).GetProperty("id").GetGuid()}/forgive", null, Token)).EnsureSuccessStatusCode();
        await alice.Book(App.At(19, day: 3));
        Assert.Equal("", await app.Failures());

        async Task<System.Text.Json.JsonElement> Profile() => await (await alice.GetAsync("/guests/me", Token)).Read();
    }

    [Fact]
    public async Task The_reminder_follows_a_visit_that_is_moved()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19, day: 3));

        // Moved before the reminder: only the new one comes.
        (await alice.Move(id, App.At(19, day: 5))).EnsureSuccessStatusCode();
        await app.Until(App.At(19, day: 3));
        Assert.Equal(0, await Reminders());
        await app.Until(App.At(19, day: 4));
        Assert.Equal(1, await Reminders());

        // Moved after it: there has to be another one.
        (await alice.Move(id, App.At(20, day: 9))).EnsureSuccessStatusCode();
        await app.Until(App.At(20, day: 8));
        Assert.Equal(2, await Reminders());

        // Moved to a time that is less than a day away, or cancelled: none.
        (await alice.Move(id, App.At(21, day: 12))).EnsureSuccessStatusCode();
        (await alice.Move(id, App.At(21, day: 8))).EnsureSuccessStatusCode();
        (await alice.Do(id, "cancel")).EnsureSuccessStatusCode();
        await app.Until(App.At(12, day: 13));
        Assert.Equal(2, await Reminders());
        Assert.Equal("", await app.Failures());

        async Task<int> Reminders() => (await alice.Messages()).Count(message => message.StartsWith("See you soon", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Someone_who_has_seen_an_older_time_does_not_move_the_visit()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19));
        var seen = (await alice.GetAsync($"/reservations/{id}", Token)).Headers.ETag;

        (await app.Staff().Move(id, App.At(20))).EnsureSuccessStatusCode();
        await (await alice.Move(id, App.At(18), seen)).ShouldBe(HttpStatusCode.PreconditionFailed, "precondition_failed");
        (await alice.Move(id, App.At(18), (await alice.GetAsync($"/reservations/{id}", Token)).Headers.ETag)).EnsureSuccessStatusCode();
        Assert.Equal(App.At(18), (await alice.Reservation()).GetProperty("startsAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Guests_neither_see_nor_change_the_visits_of_others()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        var id = await alice.Hold(App.At(19));

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/reservations/{id}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/reservations/{id}/steps", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.Do(id, "confirm")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.Do(id, "cancel")).StatusCode);
        (await alice.Do(id, "confirm")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.Move(id, App.At(20))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.Do(id, "cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.Do(id, "seat")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync("/board?evening=2027-01-01", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Stranger().TryBook(App.At(17))).StatusCode);

        // Someone on the phone is as good as the guest.
        (await app.Staff().Do(id, "cancel")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_profile_keeps_what_a_request_leaves_out()
    {
        await using var app = await postgres.Open();
        var alice = await app.Guest();
        (await alice.PatchAsJsonAsync("/guests/me", new { wishes = "No nuts" }, Token)).EnsureSuccessStatusCode();
        (await alice.PatchAsJsonAsync("/guests/me", new { name = "Alice B." }, Token)).EnsureSuccessStatusCode();
        var profile = await (await alice.GetAsync("/guests/me", Token)).Read();
        Assert.Equal(("Alice B.", "No nuts"), (profile.GetProperty("name").GetString(), profile.GetProperty("wishes").GetString()));

        (await alice.PatchAsJsonAsync("/guests/me", new { wishes = (string?)null }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await (await alice.GetAsync("/guests/me", Token)).Read()).GetProperty("wishes").ValueKind);
    }

    /// <summary>Lets no one see the tables until as many have asked as it waits for. Then it is open for good.</summary>
    private sealed class Gate(int waitsFor)
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _isClosed;
        private int _asked;

        public bool WasReached => _open.Task.IsCompletedSuccessfully;

        public void Close() => _isClosed = true;

        public void Guard(IServiceCollection services)
        {
            var real = services.Last(service => service.ServiceType == typeof(IFloorLookup));
            services.Remove(real);
            services.AddScoped<IFloorLookup>(provider => new Guarded(
                (IFloorLookup)(real.ImplementationFactory?.Invoke(provider) ?? ActivatorUtilities.CreateInstance(provider, real.ImplementationType!)), this));
        }

        private async Task Pass()
        {
            if (_isClosed)
            {
                if (Interlocked.Increment(ref _asked) == waitsFor)
                {
                    _open.SetResult();
                }

                await _open.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        private sealed class Guarded(IFloorLookup real, Gate gate) : IFloorLookup
        {
            public async Task<IReadOnlyList<TableItem>> Tables(CancellationToken cancellationToken)
            {
                await gate.Pass();
                return await real.Tables(cancellationToken);
            }
        }
    }
}
