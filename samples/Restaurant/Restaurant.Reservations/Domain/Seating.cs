using Restaurant.Floor.Contracts;
using Ryoiki;

namespace Restaurant.Reservations.Domain;

/// <summary>A table for a while.</summary>
public sealed record Slot(TableId Table, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>When the restaurant takes guests. All times are UTC, see the README.</summary>
public sealed class OpeningHours
{
    public TimeOnly Opens { get; set; } = new(17, 0);

    public TimeOnly Closes { get; set; } = new(23, 0);

    /// <summary>When a visit can begin, so that it is over before the restaurant closes.</summary>
    public IEnumerable<DateTimeOffset> Times(DateOnly evening)
    {
        var last = new DateTimeOffset(evening, Closes, TimeSpan.Zero) - Seating.Visit;
        for (var time = new DateTimeOffset(evening, Opens, TimeSpan.Zero); time <= last; time += Seating.Step)
        {
            yield return time;
        }
    }
}

/// <summary>The rules about time and tables that do not belong to a single reservation. Pure, so it needs no injection.</summary>
[Service]
public static partial class Seating
{
    public static readonly TimeSpan Visit = TimeSpan.FromHours(2);

    public static readonly TimeSpan Step = TimeSpan.FromMinutes(30);

    /// <summary>How long a table is held for someone who has just chosen it.</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(15);

    /// <summary>The same for someone on the waitlist, who first has to notice.</summary>
    public static readonly TimeSpan OfferFor = TimeSpan.FromHours(1);

    /// <summary>How late guests may be.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan RemindBefore = TimeSpan.FromDays(1);

    public static DateOnly Evening(this DateTimeOffset time) => DateOnly.FromDateTime(time.UtcDateTime);

    /// <summary>The smallest table that is large enough and free for a whole visit. Null if there is none.</summary>
    public static Slot? Choose(IEnumerable<TableItem> tables, IReadOnlyCollection<Slot> taken, PartySize party, DateTimeOffset startsAt)
    {
        var endsAt = startsAt + Visit;
        return tables
            .Where(table => table.IsInService && table.Seats >= party
                && !taken.Any(slot => slot.Table == table.Id && slot.StartsAt < endsAt && startsAt < slot.EndsAt))
            .OrderBy(table => table.Seats.Value)
            .Select(table => new Slot(table.Id, startsAt, endsAt))
            .FirstOrDefault();
    }
}
