using Restaurant.Floor.Contracts;
using Ryoiki;

namespace Restaurant.Floor.Domain;

/// <summary>A table knows nothing of who sits there. That changes all evening, and is the business of the reservations.</summary>
[Aggregate]
public closed partial record Table(TableId Id)
{
    public static Decision<InService> Place(TableId id, TableLabel label, PartySize seats) => new InService(id, label, seats);

    public sealed partial record InService(TableId Id, TableLabel Label, PartySize Seats) : Table(Id)
    {
        public Decision<OutOfService> Close() => new OutOfService(Id, Label, Seats).Raise(new TableClosed(Id));
    }

    public sealed partial record OutOfService(TableId Id, TableLabel Label, PartySize Seats) : Table(Id)
    {
        public Decision<InService> Open() => new InService(Id, Label, Seats).Raise(new TableOpened(Id));
    }
}
