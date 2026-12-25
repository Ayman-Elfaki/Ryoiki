using System.Globalization;
using Restaurant.Guests.Contracts;
using Restaurant.Guests.Domain;
using Restaurant.Reservations.Contracts;
using Ryoiki;

namespace Restaurant.Guests;

// The reservations do not know how guests are told about anything. They say what happened, and this module writes to them. Each handler
// writes to its own database, together with the proof that it ran, so nobody gets the same message twice.

[On]
public static partial class AskToConfirm
{
    static Decision<Message.Sent> Handle(ReservationHeld held, TimeProvider clock) => Message.Send(
        held.Guest,
        $"{(held.FromWaitlist ? "A table has become free" : "We hold a table")} for {held.Party} on {held.StartsAt.Text()}. Please confirm by {held.HeldUntil.Text()}, or it goes to someone else.",
        clock.GetUtcNow());
}

[On]
public static partial class SayWhenToCome
{
    static Decision<Message.Sent> Handle(ReservationConfirmed confirmed, TimeProvider clock) =>
        Message.Send(confirmed.Guest, $"Your table for {confirmed.Party} on {confirmed.StartsAt.Text()} is reserved.", clock.GetUtcNow());
}

[On]
public static partial class SayNewTime
{
    static Decision<Message.Sent> Handle(ReservationMoved moved, TimeProvider clock) =>
        Message.Send(moved.Guest, $"Your visit is now on {moved.StartsAt.Text()}.", clock.GetUtcNow());
}

[On]
public static partial class RemindOfVisit
{
    static Decision<Message.Sent> Handle(VisitIsNear visit, TimeProvider clock) =>
        Message.Send(visit.Guest, $"See you soon: your table for {visit.Party} is reserved for {visit.StartsAt.Text()}.", clock.GetUtcNow());
}

[On]
public static partial class SayWhatIsOver
{
    static Decision<Message.Sent> Handle(ReservationReleased released, TimeProvider clock) => Message.Send(released.Guest, released.Reason switch
    {
        ReleaseReason.Cancelled => $"Your visit on {released.StartsAt.Text()} is cancelled.",
        ReleaseReason.Lapsed => $"You have not confirmed in time, so the table on {released.StartsAt.Text()} went to someone else.",
        ReleaseReason.Missed => $"We missed you on {released.StartsAt.Text()}. After {Guest.Patience} times you cannot reserve any more.",
        _ => throw new InvalidOperationException($"{released.Reason} is unknown."),
    }, clock.GetUtcNow());
}

[On]
public static partial class Apologize
{
    static Decision<Message.Sent> Handle(NoTableLeft left, TimeProvider clock) => Message.Send(
        left.Guest, $"We are sorry: your table on {left.StartsAt.Text()} cannot be used, and all others are taken. Please call us.", clock.GetUtcNow());
}

/// <summary>Hears of the same event as <see cref="SayWhatIsOver"/>. Only one of its reasons counts, and the others are done at once.</summary>
[On]
[OnError("guest.not_missed", Reaction.Skip)]
public static partial class CountMissedVisit
{
    private static readonly DomainError NotMissed = new("guest.not_missed", "The guest has said so in time.");

    static Decision<Guest> Handle(ReservationReleased released, [Load] Guest guest, TimeProvider clock) =>
        released.Reason != ReleaseReason.Missed ? NotMissed : guest switch
        {
            Guest.Welcome welcome => welcome.Miss(clock.GetUtcNow()),
            Guest.Barred barred => barred.Miss().As<Guest>(),
        };
}

internal static class Times
{
    public static string Text(this DateTimeOffset time) => time.ToString("dddd, d MMMM, HH:mm", CultureInfo.InvariantCulture);
}
