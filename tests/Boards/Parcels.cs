using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct ParcelId;

[Id]
public readonly partial record struct StopId;

[Event("boards.parcel_sent")]
public sealed partial record ParcelSent(ParcelId ParcelId, OfficeId? Office = null);

[Event("boards.parcel_scanned")]
public sealed partial record ParcelScanned(ParcelId ParcelId, string Place);

[Event("boards.parcel_delivered")]
public sealed partial record ParcelDelivered(ParcelId ParcelId);

[Event("boards.parcel_signed")]
public sealed partial record ParcelSigned(ParcelId ParcelId);

[Entity]
public sealed partial record Stop(StopId Id, string Place)
{
    public static Stop Create(string place) => new(StopId.New(), place);
}

/// <summary>Remembers its steps, is deleted a month after its end, and can be sent again with the same ID.</summary>
[Workflow(History = true, KeepEnded = "30.00:00:00"), Watched]
public closed partial record Parcel(ParcelId Id)
{
    [On]
    public static Decision<Travelling> Begin(ParcelSent sent) => new Travelling(sent.ParcelId, sent.Office, []);

    public sealed partial record Travelling(ParcelId Id, OfficeId? Office, EntityList<Stop> Stops) : Parcel(Id)
    {
        [On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)]
        public Decision<Travelling> Scan(ParcelScanned scanned) => scanned.Place == ""
            ? new DomainError("parcel.nowhere", "A scan needs a place.")
            : this with { Stops = Stops.With(Stop.Create(scanned.Place)) };

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Delivered> Arrive(ParcelDelivered delivered) => new Delivered(Id, Office, Stops);

        [On(After = "7.00:00:00")]
        public Decision<Lost> Lose() => new Lost(Id, Office);
    }

    public sealed partial record Delivered(ParcelId Id, OfficeId? Office, EntityList<Stop> Stops) : Parcel(Id)
    {
        [On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)]
        public Decision<Signed> Sign(ParcelSigned signed) => new Signed(Id, Office, Stops);
    }

    public sealed partial record Signed(ParcelId Id, OfficeId? Office, EntityList<Stop> Stops) : Parcel(Id);

    public sealed partial record Lost(ParcelId Id, OfficeId? Office) : Parcel(Id);
}

/// <summary>Follows the scans as well, so a scan is only done when both are.</summary>
[On]
public static partial class NoteScan
{
    static void Handle(ParcelScanned scanned)
    {
    }
}
