using System.Net;
using System.Net.Http.Json;

namespace Restaurant.Tests;

/// <summary>The waitlist, the room, and what the staff do.</summary>
public sealed class EveningTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_table_that_becomes_free_is_offered_to_one_after_another()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var (alice, bob, chloe, dan) = (await app.Guest(), await app.Guest("Bob"), await app.Guest("Chloe"), await app.Guest("Dan"));
        var id = await alice.Book(App.At(19));

        // Dan came first, but there are too many of them. He must not stand in the way.
        await dan.Wait(party: 4, from: "19:00", until: "19:00");
        await bob.Wait(from: "19:00", until: "19:00");
        await chloe.Wait(from: "19:00", until: "19:00");
        await app.Settle();
        Assert.Empty(await bob.Messages());

        (await alice.Do(id, "cancel")).EnsureSuccessStatusCode();
        await app.Settle();
        Assert.Equal("Held", (await bob.Reservation()).GetProperty("state").GetString());
        Assert.StartsWith("A table has become free", Assert.Single(await bob.Messages()));
        Assert.Empty(await chloe.Messages());

        // Bob has an hour. Then it is Chloe's turn, and not Bob's again.
        await app.Until(App.Start.AddMinutes(60).AddSeconds(1));
        Assert.Equal("Lapsed", (await bob.Reservation()).GetProperty("reason").GetString());
        var offered = (await chloe.Reservation()).GetProperty("id").GetGuid();
        (await chloe.Do(offered, "confirm")).EnsureSuccessStatusCode();
        await app.Until(App.At(18));
        Assert.Equal("Confirmed", await app.State(offered));
        Assert.Equal("Released", (await bob.Reservation()).GetProperty("state").GetString());
        Assert.Equal("", await app.Failures());
    }

    [Fact]
    public async Task Several_free_tables_are_offered_at_once_and_nobody_waits_twice()
    {
        await using var app = await postgres.Open();
        var (first, second) = (await app.Table("T1", 2), await app.Table("T2", 2));
        var staff = app.Staff();
        await Close(staff, first);
        await Close(staff, second);
        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        await alice.Wait();
        await bob.Wait();
        await (await alice.PostAsJsonAsync("/waitlist", new { evening = "2027-01-01", party = 2, from = "17:00", until = "18:00" }, Token))
            .ShouldBe(HttpStatusCode.Conflict, "waitlist.joined");

        (await staff.PostAsync($"/tables/{first}/open", null, Token)).EnsureSuccessStatusCode();
        (await staff.PostAsync($"/tables/{second}/open", null, Token)).EnsureSuccessStatusCode();
        await app.Settle();
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM reservations.reservations WHERE state = 'Held'"));
        Assert.Equal(App.At(17), (await bob.Reservation()).GetProperty("startsAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Whoever_leaves_the_list_or_waits_in_vain_is_offered_nothing()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var (alice, bob, chloe) = (await app.Guest(), await app.Guest("Bob"), await app.Guest("Chloe"));
        var id = await alice.Book(App.At(19));
        await bob.Wait(from: "19:00", until: "19:00");
        await chloe.Wait(from: "19:00", until: "19:00");
        var entry = (await (await bob.GetAsync("/waitlist", Token)).Read()).GetProperty("entries")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await chloe.DeleteAsync($"/waitlist/{entry}", Token)).StatusCode);
        (await bob.DeleteAsync($"/waitlist/{entry}", Token)).EnsureSuccessStatusCode();

        app.Clock.SetUtcNow(App.At(19));
        (await app.Staff().Do(id, "seat")).EnsureSuccessStatusCode();
        await app.Until(App.At(4, day: 1));
        Assert.Equal("Left", await Entry("Bob"));
        Assert.Equal("Passed", await Entry("Chloe"));

        // Nobody said that Alice has left.
        Assert.Equal("Finished", await app.State(id));
        Assert.Equal("", await app.Failures());

        async Task<string> Entry(string name) => await app.Scalar<string>(
            $"SELECT w.state FROM reservations.waitlist_entries w JOIN guests.guests g ON g.id = w.guest WHERE g.name = '{name}'");
    }

    [Fact]
    public async Task Walk_ins_get_a_table_only_if_nobody_was_promised_it_and_nobody_sits_there()
    {
        await using var app = await postgres.Open();
        var (table, other) = (await app.Table("T1", 2), await app.Table("T2", 2));
        var staff = app.Staff();
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19));
        Assert.Equal(table, await app.TableOf(id));

        app.Clock.SetUtcNow(App.At(17, 1));
        await (await staff.WalkIn(table)).ShouldBe(HttpStatusCode.UnprocessableEntity, "table.taken");
        await (await staff.WalkIn(other, party: 3)).ShouldBe(HttpStatusCode.UnprocessableEntity, "table.unfit");
        (await staff.WalkIn(other)).EnsureSuccessStatusCode();
        await (await staff.WalkIn(other)).ShouldBe(HttpStatusCode.UnprocessableEntity, "table.taken");

        // Their two hours are over, but they still sit there.
        app.Clock.SetUtcNow(App.At(20));
        await (await staff.WalkIn(other)).ShouldBe(HttpStatusCode.UnprocessableEntity, "table.taken");
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.WalkIn(other)).StatusCode);
    }

    [Fact]
    public async Task Guests_wait_until_those_before_them_have_left()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var staff = app.Staff();
        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        var (first, second) = (await alice.Book(App.At(17)), await bob.Book(App.At(19)));

        app.Clock.SetUtcNow(App.At(17));
        (await staff.Do(first, "seat")).EnsureSuccessStatusCode();
        app.Clock.SetUtcNow(App.At(19, 5));
        await (await staff.Do(second, "seat")).ShouldBe(HttpStatusCode.Conflict, "table.occupied");
        (await staff.Do(first, "finish")).EnsureSuccessStatusCode();
        (await staff.Do(second, "seat")).EnsureSuccessStatusCode();
        await app.Settle();
        await app.Until(App.At(20));

        Assert.Equal("Seated", await app.State(second));
        Assert.Equal("", await app.Failures());
        var board = await (await staff.GetAsync("/board?evening=2027-01-01", Token)).Read();
        Assert.Equal(["Finished", "Seated"], board.GetProperty("visits").EnumerateArray().Select(visit => visit.GetProperty("state").GetString()));
    }

    /// <summary>The guest is here, but cannot sit down. That is not their fault, and must not count as a visit they have missed.</summary>
    [Fact]
    public async Task Nobody_is_missed_while_their_table_is_still_occupied()
    {
        await using var app = await postgres.Open();
        await app.Table("T1", 2);
        var staff = app.Staff();
        var (alice, bob) = (await app.Guest(), await app.Guest("Bob"));
        var (first, second) = (await alice.Book(App.At(17)), await bob.Book(App.At(19)));
        app.Clock.SetUtcNow(App.At(17));
        (await staff.Do(first, "seat")).EnsureSuccessStatusCode();

        await app.Until(App.At(19, 40));
        Assert.Equal("Confirmed", await app.State(second));
        Assert.Equal(0, await Missed());

        // From now on they could sit down. If they do not, they are not here.
        (await staff.Do(first, "finish")).EnsureSuccessStatusCode();
        await app.Until(App.At(19, 44));
        Assert.Equal("Confirmed", await app.State(second));
        await app.Until(App.At(19, 46));
        Assert.Equal("Released", await app.State(second));
        Assert.Equal(1, await Missed());
        Assert.Equal("", await app.Failures());

        async Task<int> Missed() => (await (await bob.GetAsync("/guests/me", Token)).Read()).GetProperty("missed").GetInt32();
    }

    [Fact]
    public async Task Whoever_was_promised_a_closed_table_gets_another_one_or_an_apology()
    {
        await using var app = await postgres.Open();
        var (small, large) = (await app.Table("T1", 2), await app.Table("T2", 4));
        var staff = app.Staff();
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19, day: 1));
        await app.Settle();

        await Close(staff, small);
        await app.Settle();
        Assert.Equal(large, await app.TableOf(id));
        Assert.DoesNotContain(await alice.Messages(), message => message.StartsWith("We are sorry", StringComparison.Ordinal));

        // Now there is none. It is tried for a while, because someone could cancel, and then a person has to help.
        await Close(staff, large);
        await app.Settle();
        Assert.DoesNotContain(await alice.Messages(), message => message.StartsWith("We are sorry", StringComparison.Ordinal));
        await app.Until(App.Start.AddHours(2));
        Assert.StartsWith("We are sorry", (await alice.Messages())[0]);
        Assert.Equal("Confirmed", await app.State(id));
    }

    /// <summary>The reservation is saved after the closed table was cleared, as if both had happened in the same moment.</summary>
    [Fact]
    public async Task A_table_that_is_closed_while_someone_reserves_it_is_noticed()
    {
        await using var app = await postgres.Open();
        var (small, large) = (await app.Table("T1", 2), await app.Table("T2", 4));
        var alice = await app.Guest();
        var id = await alice.Book(App.At(19));

        // The event of the closed table is gone, so only the one of the reservation can notice.
        await app.Scalar<int>($"UPDATE floor.tables SET state = 'OutOfService' WHERE id = '{small}'");
        await app.Settle();
        Assert.Equal(large, await app.TableOf(id));
    }

    [Fact]
    public async Task The_host_furnishes_an_empty_restaurant_once()
    {
        await using var app = await postgres.Open();
        await Host.Database.Prepare(app.Services, Token);
        await Host.Database.Prepare(app.Services, Token);
        await app.Settle();
        Assert.Equal(5L, await app.Scalar<long>("SELECT count(*) FROM floor.tables"));
        Assert.Equal(4L, await app.Scalar<long>("SELECT count(*) FROM reservations.reservations WHERE state = 'Confirmed'"));
        Assert.Equal("", await app.Failures());
    }

    private static async Task Close(HttpClient staff, Guid table) =>
        (await staff.PostAsync($"/tables/{table}/close", null, Token)).EnsureSuccessStatusCode();
}
