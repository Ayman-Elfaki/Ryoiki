using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Guests.Domain;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;
using Ryoiki.Testing;

namespace Restaurant.Tests;

/// <summary>The rules, without a database.</summary>
public sealed class DomainTests
{
    private static readonly DateTimeOffset _seven = App.At(19);

    [Fact]
    public void A_party_gets_the_smallest_table_that_is_large_enough()
    {
        var (large, small, tiny) = (Table(6), Table(4), Table(2));
        Assert.Equal(small.Id, Choose([large, small, tiny], [])?.Table);
        Assert.Equal(large.Id, Choose([large, small, tiny], [Slot(small, _seven)])?.Table);
        Assert.Equal(large.Id, Choose([large, small with { IsInService = false }, tiny], [])?.Table);
        Assert.Null(Choose([tiny], []));
    }

    [Fact]
    public void Visits_may_touch_but_not_overlap()
    {
        var table = Table(4);
        Assert.NotNull(Choose([table], [Slot(table, _seven - Seating.Visit), Slot(table, _seven + Seating.Visit)]));
        Assert.Null(Choose([table], [Slot(table, _seven - Seating.Visit + TimeSpan.FromMinutes(1))]));
        Assert.Null(Choose([table], [Slot(table, _seven + Seating.Visit - TimeSpan.FromMinutes(1))]));
    }

    [Fact]
    public void The_last_visit_ends_when_the_restaurant_closes()
    {
        var times = new OpeningHours().Times(new DateOnly(2027, 1, 1)).ToList();
        Assert.Equal((App.At(17), App.At(21), 9), (times[0], times[^1], times.Count));
    }

    [Fact]
    public void A_hold_can_be_confirmed_until_it_is_over_and_never_lasts_longer_than_the_start()
    {
        var held = Held(_seven.AddHours(-1));
        Assert.Equal(ReservationErrors.TooLateToConfirm, held.Confirm(held.HeldUntil).ShouldBeRejected<DomainError>());
        held.Confirm(held.HeldUntil.AddTicks(-1)).ShouldBeAccepted(out var events);
        Assert.IsType<ReservationConfirmed>(Assert.Single(events));

        Assert.Equal(_seven, Held(_seven.AddHours(1)).HeldUntil);
    }

    [Fact]
    public void Guests_are_missed_only_after_a_while_and_seated_only_shortly_before()
    {
        var confirmed = Held(_seven.AddHours(-1)).Confirm(App.Start).ShouldBeAccepted();
        Assert.Equal(ReservationErrors.MovedOn, confirmed.Miss(_seven + Seating.Grace - TimeSpan.FromTicks(1)).ShouldBeRejected<DomainError>());
        Assert.Equal(ReservationErrors.MovedOn, confirmed.KeepWaiting(_seven + Seating.Grace - TimeSpan.FromTicks(1)).ShouldBeRejected<DomainError>());
        Assert.Equal(ReleaseReason.Missed, confirmed.Miss(_seven + Seating.Grace).ShouldBeAccepted().Reason);
        Assert.Equal(ReservationErrors.TooEarly, confirmed.Seat(_seven.AddMinutes(-31)).ShouldBeRejected<DomainError>());
        confirmed.Seat(_seven.AddMinutes(-30)).ShouldBeAccepted();
    }

    [Fact]
    public void A_guest_who_misses_three_visits_is_barred_until_someone_forgives()
    {
        var guest = Guest.Register(GuestId.New(), Value(GuestName.Parse("Alice")), Value(Email.Parse("alice@example.com"))).ShouldBeAccepted();
        for (var i = 1; i < Guest.Patience; i++)
        {
            guest = Assert.IsType<Guest.Welcome>(guest.Miss(_seven).ShouldBeAccepted());
        }

        var barred = Assert.IsType<Guest.Barred>(guest.Miss(_seven).ShouldBeAccepted());
        Assert.Equal(0, barred.Forgive().ShouldBeAccepted().Missed);
    }

    private static Reservation.Held Held(DateTimeOffset until) => Reservation.Hold(
        ReservationId.New(), GuestId.New(), Value(GuestName.Parse("Alice")), Size(2), new Slot(TableId.New(), _seven, _seven + Seating.Visit), until)
        .ShouldBeAccepted();

    private static Slot? Choose(IEnumerable<TableItem> tables, IReadOnlyCollection<Slot> taken) => Seating.Choose(tables, taken, Size(3), _seven);

    private static TableItem Table(int seats) => new(TableId.New(), Value(TableLabel.Parse($"For {seats}")), Size(seats), true);

    private static Slot Slot(TableItem table, DateTimeOffset startsAt) => new(table.Id, startsAt, startsAt + Seating.Visit);

    private static PartySize Size(int people) => Value(PartySize.Parse(people));

    private static T Value<T>(Result<T> result) where T : notnull => result.TryGetValue(out T? value) ? value : throw new InvalidOperationException($"{result}");
}
