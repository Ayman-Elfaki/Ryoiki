using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct BookingId;

[Event("boards.booked")]
public sealed partial record Booked(BookingId BookingId, DateTimeOffset? ExpiresAt);

/// <summary>Has a deadline that can move, be lifted and come back, and one that follows from it.</summary>
[Workflow]
public closed partial record Booking(BookingId Id)
{
    [On]
    public static Decision<Held> Begin(Booked booked) => new Held(booked.BookingId, booked.ExpiresAt, 0, 0);

    public sealed partial record Held(BookingId Id, DateTimeOffset? ExpiresAt, int Warnings, int Notes) : Booking(Id)
    {
        public DateTimeOffset? WarnAt => ExpiresAt?.AddHours(-1);

        public Decision<Held> Until(DateTimeOffset? time) => this with { ExpiresAt = time };

        public Decision<Held> Note() => this with { Notes = Notes + 1 };

        [On(At = nameof(WarnAt))]
        public Decision<Held> Warn() => this with { Warnings = Warnings + 1 };

        [On(At = nameof(ExpiresAt))]
        public Decision<Lapsed> Lapse() => new Lapsed(Id, ExpiresAt!.Value);
    }

    /// <summary>Its deadline is never null.</summary>
    public sealed partial record Lapsed(BookingId Id, DateTimeOffset At) : Booking(Id)
    {
        public DateTimeOffset ForgetAt => At.AddDays(1);

        [On(At = nameof(ForgetAt))]
        public Decision<Forgotten> Forget() => new Forgotten(Id);
    }

    public sealed partial record Forgotten(BookingId Id) : Booking(Id);
}
