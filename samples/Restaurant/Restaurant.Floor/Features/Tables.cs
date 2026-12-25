using Restaurant.Floor.Contracts;
using Restaurant.Floor.Domain;
using Restaurant.Guests.Contracts;
using Ryoiki;

namespace Restaurant.Floor.Features;

[Feature(Verb.Post, "/tables"), Require<Staff>]
public static partial class AddTable
{
    public sealed partial record Command(TableLabel Label, PartySize Seats);

    public sealed record Response(TableId Id);

    static Decision<Table.InService> Handle(Command command) => Table.Place(TableId.New(), command.Label, command.Seats);

    static Response Respond(Table.InService table) => new(table.Id);
}

/// <summary>For the host, which furnishes an empty restaurant with it. Nobody is signed in then.</summary>
[Feature]
public static partial class ImportTable
{
    public sealed partial record Command(TableLabel Label, PartySize Seats);

    static Decision<Table.InService> Handle(Command command) => Table.Place(TableId.New(), command.Label, command.Seats);
}

/// <summary>Whoever was promised this table hears nothing yet. The reservations look for another one first.</summary>
[Feature(Verb.Post, "/tables/{id}/close"), Require<Staff>]
public static partial class CloseTable
{
    public sealed partial record Command([Traced] TableId Id);

    static Decision<Table.OutOfService> Handle(Command command, [Load] Table.InService table) => table.Close();
}

[Feature(Verb.Post, "/tables/{id}/open"), Require<Staff>]
public static partial class OpenTable
{
    public sealed partial record Command([Traced] TableId Id);

    static Decision<Table.InService> Handle(Command command, [Load] Table.OutOfService table) => table.Open();
}
