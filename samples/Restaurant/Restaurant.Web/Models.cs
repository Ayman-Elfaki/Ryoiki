using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Ryoiki;

namespace Restaurant.Web;

// What the restaurant answers. IDs and values are the types of the contracts, so they are checked again on arrival.

public sealed record FreeTimes(DateOnly Evening, IReadOnlyList<TimeItem> Times);

public sealed record TimeItem(DateTimeOffset StartsAt, bool IsFree);

public sealed record ReservationItem(
    ReservationId Id, string State, PartySize Party, DateTimeOffset StartsAt, DateTimeOffset? HeldUntil, ReleaseReason? Reason, long Version);

public sealed record StepList(IReadOnlyList<WorkflowStep> Steps);

public sealed record WorkflowStep(string State, string? Cause, DateTimeOffset At);

public sealed record Waitlist(IReadOnlyList<WaitlistItem> Entries);

public sealed record WaitlistItem(Guid Id, string State, DateOnly Evening, PartySize Party, DateTimeOffset? From, DateTimeOffset? Until);

public sealed record GuestProfile(GuestId Id, GuestName Name, string? Wishes, int Missed, bool IsWelcome);

public sealed record MessageItem(Guid Id, string Text, DateTimeOffset At);

public sealed record Board(DateTimeOffset Opens, DateTimeOffset Closes, IReadOnlyList<TableItem> Tables, IReadOnlyList<Visit> Visits, int Waiting);

public sealed record Visit(
    ReservationId Id, string State, GuestId? Guest, GuestName Name, PartySize Party, TableId? Table, DateTimeOffset StartsAt, DateTimeOffset? EndsAt,
    DateTimeOffset? SeatedAt, ReleaseReason? Reason);

public sealed record RestaurantClock(DateTimeOffset Now, TimeSpan Ahead);

public sealed record WorkQueue(string Module, string Name, int Waiting, int Done, int Dead, IReadOnlyList<WorkItem> Latest);

public sealed record WorkItem(Guid Id, string Name, string State, int Attempts, DateTimeOffset DueAt, string? Failure);

/// <param name="Path">Where the dead work of its module and kind is.</param>
public sealed record DeadWorkGroup(string Module, string Path, DeadGroup Group)
{
    public string Key => $"{Path} {Group.Name} {Group.Kind}";
}

public sealed record ModuleSchedule(string Module, Schedule Schedule)
{
    public string Path => $"/ops/{Module}/schedules/{Uri.EscapeDataString(Schedule.Job)}";
}

public static class Display
{
    public static string Time(this DateTimeOffset time) => $"{time:HH:mm}";

    public static string Day(this DateTimeOffset time) => $"{time:ddd d MMM}";

    public static string Day(this DateOnly day) => $"{day:ddd d MMM}";

    /// <summary>As it is written in a URL.</summary>
    public static string Iso(this DateOnly day) => $"{day:yyyy-MM-dd}";

    public static DateOnly Date(this DateTimeOffset time) => DateOnly.FromDateTime(time.UtcDateTime);

    public static string People(this PartySize party) => party.Value == 1 ? "1 person" : $"{party.Value} people";
}
