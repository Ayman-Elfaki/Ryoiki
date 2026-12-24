using System.Linq.Expressions;
using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct WareId;

[Id]
public readonly partial record struct PartId;

[Value<string>(MaxLength = 60)]
public sealed partial record WareName;

[Value<decimal>(Min = 0)]
public sealed partial record Price;

[Value<int>(Min = 1)]
public sealed partial record Pieces;

[Value<DateTimeOffset>]
public sealed partial record Since;

[Entity]
public sealed partial record WarePart(PartId Id, WareName Name, Pieces Pieces, Price Price)
{
    public static WarePart Create(WareName name, Pieces pieces, Price price) => new(PartId.New(), name, pieces, price);
}

/// <summary>Stored by name, so SQL sorts Coarse before Fine.</summary>
public enum Grade
{
    Fine,
    Coarse,
}

/// <summary>Stored as JSON.</summary>
public sealed record Maker(WareName Name);

/// <summary>Only an offered one has a price, so that column can be null.</summary>
[Aggregate(Stamped = true)]
public closed partial record Ware(WareId Id)
{
    /// <summary>The name is also that of its maker.</summary>
    public static Decision<Offered> Offer(WareId id, WareId? replaces, WareName name, Price price, Since since, params ReadOnlySpan<WarePart> parts) =>
        new Offered(id, replaces, name, price, since, price.Value < 100 ? Grade.Coarse : Grade.Fine, price.Value > 20, new(name), [.. parts]);

    public sealed partial record Offered(
        WareId Id, WareId? Replaces, WareName Name, Price Price, Since Since, Grade Grade, bool IsDear, Maker Maker, EntityList<WarePart> Parts) : Ware(Id)
    {
        public Decision<Gone> Withdraw() => new Gone(Id, Name);
    }

    public sealed partial record Gone(WareId Id, WareName Name) : Ware(Id);
}

/// <summary>Looks into values, of the ware as well as of its parts.</summary>
[Specification]
public sealed partial record Costly(string Start, decimal Least)
{
    Expression<Func<Ware.Offered, bool>> Criteria() => ware =>
        ware.Name.Value.StartsWith(Start) && ware.Parts.Any(part => part.Pieces.Value * part.Price.Value >= Least);
}
