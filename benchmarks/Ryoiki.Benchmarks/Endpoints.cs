namespace Ryoiki.Benchmarks;

// Endpoints that do nothing, so that only reading the request, the pipeline and writing the response are measured.

[Feature(Verb.Get, "/things/{id}"), Public]
public static partial class GetThing
{
    public sealed record Query(BasketId Id, int Size = 20);

    static int Handle(Query query) => query.Size;
}

[Feature(Verb.Post, "/flat/{id}"), Public]
public static partial class PostFlat
{
    public sealed record Command(BasketId Id, Label Name, Amount Amount, string? Comment, bool Urgent);

    static int Handle(Command command) => command.Amount.Value;
}

[Feature(Verb.Post, "/wide"), Public]
public static partial class PostWide
{
    public sealed record Command(
        string FirstName, string LastName, string Street, string City, string Country, string PostalCode, string Phone, string Mail,
        int Age, int Height, int Weight, int Floor, int Rooms, int Windows, int Doors, int Year,
        bool HasDog, bool HasCat, bool HasCar, bool HasBike, decimal Income, decimal Rent, Guid Reference, Guid Agent);

    static int Handle(Command command) => command.Age;
}

[Feature(Verb.Post, "/nested"), Public]
public static partial class PostNested
{
    public sealed record Command(BasketId Id, NonEmpty<Line> Lines, IReadOnlyList<Label> Tags);

    public sealed record Line(Label Label, Amount Amount, decimal Price);

    static int Handle(Command command) => command.Lines.Count;
}

/// <summary>Has a property that the serializer reads as a whole.</summary>
[Feature(Verb.Post, "/whole"), Public]
public static partial class PostWhole
{
    public sealed record Command(Dictionary<string, List<string>> Groups, string Name);

    static int Handle(Command command) => command.Groups.Count;
}
