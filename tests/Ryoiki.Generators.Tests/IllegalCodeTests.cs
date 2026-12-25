using Microsoft.CodeAnalysis;

namespace Ryoiki.Generators.Tests;

/// <summary>What the library promises to keep from compiling. Each case changes valid code in one way.</summary>
public sealed class IllegalCodeTests
{
    [Theory]
    // The language itself.
    [InlineData("CS1061", "static object Bad(Cart.Done cart) => cart.Close(default);")]
    [InlineData("CS8509", "static int Bad(Cart cart) => cart switch { Cart.Open => 1 };")]
    [InlineData("CS8509", "static int Bad(Result<string> result) => result switch { string => 1 };")]
    [InlineData("CS7036", "[Feature(Verb.Get)] internal static partial class Bad { static Result Handle() => Result.Ok; }")]
    // Construction.
    [InlineData("RYK001", "static object Bad(CartId id) => new Cart.Open(id, [], [], null);")]
    [InlineData("RYK001", "static object Bad(Cart.Open cart) => cart with { Limit = 3 };")]
    [InlineData("RYK001", "static object Bad(Item item, Amount amount) => item with { Amount = amount };")]
    [InlineData("RYK001", "static object Bad(ItemId id, Name name, Amount amount) => new Item(id, name, amount);")]
    [InlineData("RYK001", "static Decision<Cart.Open> Bad(Cart.Open cart) => cart;")]
    [InlineData("RYK001", "static Decision<Cart.Open> Bad(Cart.Open cart) => new Decision<Cart.Open>.Accepted(cart, []);")]
    [InlineData("RYK001", "static Decision<Cart.Open> Bad(Cart.Open cart, Shipped shipped) => cart.Raise(shipped);")]
    [InlineData("RYK001", "static (Decision<Cart.Open>, int) Bad(Cart.Open cart) => (cart, 1);")]
    [InlineData("RYK001", "static (Decision<Cart.Open>, int) Bad(Cart.Open cart) { var both = (cart, 1); return both; }")]
    [InlineData("RYK001", "static Name Bad() => Name.Rehydrate(\"NOT VALID\");")]
    [InlineData("RYK001", "static object Bad(Decision<Cart.Open>.Accepted accepted) => accepted with { Events = [] };")]
    [InlineData("RYK001", "static IEnumerable<Name> Bad(string[] texts) => texts.Select(Name.Rehydrate);")]
    [InlineData("RYK001", "static Func<Cart.Open, IEvent, Decision<Cart.Open>> Bad() => DecisionExtensions.Raise;")]
    [InlineData("RYK002", "static CartId Bad() => default;")]
    [InlineData("RYK002", "static CartId Bad() => default(CartId);")]
    [InlineData("RYK002", "static CartId Bad() => new();")]
    // The new state would be thrown away.
    [InlineData("RYK014", "static Result Bad(Cart.Open cart, Item item) { cart.Add(item); return Result.Ok; }")]
    // Only the aggregate itself decides that it is removed.
    [InlineData("RYK001", "static Decision<Removed<Cart.Open>> Bad(Cart.Open cart) => cart.AsRemoved();")]
    [InlineData("RYK001", "static Func<Decision<Removed<Cart.Open>>> Bad(Cart.Open cart) => cart.AsRemoved;")]
    [InlineData("RYK001", "static Decision<Removed<Cart.Open>> Bad(Removed<Cart.Open> cart) => cart;")]
    [InlineData("RYK001", "static Decision<Removed<Cart.Open>> Bad(Removed<Cart.Open> cart) => new Decision<Removed<Cart.Open>>.Accepted(cart, []);")]
    [InlineData("RYK014", "static void Bad(Cart.Open cart, Item item) => new[] { cart.Add(item) }.AllOrNothing();")]
    [InlineData("RYK014", "static void Bad(Cart.Open? cart, Item item) => cart?.Add(item);")]
    [InlineData("RYK014", "static async Task Bad(Task<Decision<Cart.Open>> cart) => await cart;")]
    [InlineData("RYK014", "static void Bad(List<Cart.Open> carts, Item item) => carts.ForEach(cart => cart.Add(item));")]
    // A handler that returns a state without its decision would answer with the state and save nothing.
    [InlineData("RYK010", "[Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { static Cart.Done Handle() => null!; }")]
    [InlineData("RYK010", "[Feature] public static partial class Bad { static Result<Cart.Done> Handle() => null!; }")]
    [InlineData("RYK010", "[Feature] public static partial class Bad { static Task<Result<IReadOnlyList<Cart>>> Handle() => null!; }")]
    [InlineData("RYK010", "[Feature] public static partial class Bad { static Result<Decision<Cart.Done>> Handle() => null!; }")]
    // Reads never commit, so what they decide or queue would be lost without a word.
    [InlineData("RYK010", "[Feature] public static partial class Bad { public sealed record Query(CartId Id); static Decision<Cart.Open> Handle(Query query) => Cart.Start(query.Id); }")]
    [InlineData("RYK010", "[Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Query(CartId Id); static Decision<Cart.Open> Handle(Query query) => Cart.Start(query.Id); }")]
    [InlineData("RYK010", "[Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { static Result Handle(IJobScheduler jobs) => Result.Ok; }")]
    [InlineData("RYK010", "[Feature] public static partial class Bad { public sealed record Query(CartId Id); static (Decision<Cart.Open>, Decision<Cart.Open>) Handle(Query query) => (Cart.Start(query.Id), Cart.Start(query.Id)); }")]
    [InlineData("RYK010", "[Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { static (Decision<Cart.Open>, Decision<Cart.Open>) Handle() => (Cart.Start(CartId.New()), Cart.Start(CartId.New())); }")]
    // Something next to a decision would be dropped, and a list of pairs is neither one commit nor one per decision.
    [InlineData("RYK010", "[Feature] public static partial class Bad { static (Decision<Cart.Open>, int) Handle() => (Cart.Start(CartId.New()), 1); }")]
    [InlineData("RYK010", "[Feature] public static partial class Bad { static IEnumerable<(Decision<Cart.Open>, Decision<Cart.Open>)> Handle() => []; }")]
    // Decisions of an event handler would commit apart from the proof that it ran.
    [InlineData("RYK010", "[On] public static partial class Bad { static IEnumerable<Decision<Cart.Open>> Handle(Closed closed) => []; }")]
    // Rows.
    [InlineData("RYK006", "static void Bad(ShopDb db) => db.Set<CartRow>().Local.Clear();")]
    [InlineData("RYK006", "static void Bad(ShopDb db, CartRow row) => db.Remove(row);")]
    [InlineData("RYK006", "static void Bad(ShopDb db, CartRow row) => db.RemoveRange(row);")]
    [InlineData("RYK006", "static void Bad(ShopDb db, object row) => db.Entry(row).State = EntityState.Deleted;")]
    [InlineData("RYK006", "static void Bad(ShopDb db) => db.ChangeTracker.Clear();")]
    [InlineData("RYK006", "static void Bad(ShopDb.Reads reads) => reads.Carts.AsTracking();")]
    [InlineData("RYK006", "static void Bad(CartRow row) => row.Items.Clear();")]
    [InlineData("RYK006", "static void Bad(CartRow row) => row.State = \"Done\";")]
    [InlineData("RYK006", "static object Bad() => new CartRow();")]
    [InlineData("RYK006", "static void Bad(ShopDb db) => db.SaveChanges();")]
    [InlineData("RYK006", "static void Bad(ShopDb db) => db.Set<CartRow>().ExecuteDelete();")]
    [InlineData("RYK006", "static void Bad(ShopDb db) => db.Set<CartRow>().ExecuteUpdate(set => set.SetProperty(row => row.State, \"x\"));")]
    // Generated code could not apply these, and nobody would notice that something is missing.
    [InlineData("RYK010", "private sealed class Bad : IEntityTypeConfiguration<CartRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } }")]
    [InlineData("RYK010", "internal sealed class Bad<T> : IEntityTypeConfiguration<CartRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } }")]
    [InlineData("RYK010", "internal sealed class Bad(ShopDb db) : IEntityTypeConfiguration<CartRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) => db.ToString(); }")]
    [InlineData("RYK010", "internal sealed class Bad : IEntityTypeConfiguration<CartRow> { private Bad() { } public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } }")]
    [InlineData("RYK010", "internal sealed record Bad : IEntityTypeConfiguration<CartRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } }")]
    [InlineData("RYK010", "internal struct Bad : IEntityTypeConfiguration<CartRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } }")]
    [InlineData("RYK010", "internal sealed class Bad : IEntityTypeConfiguration<CartRow>, IEntityTypeConfiguration<CartItemsRow> { public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartRow> cart) { } public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartItemsRow> item) { } }")]
    public Task Misuse(string id, string member) => Fails(id, Sources.Everything + $"\nstatic class Misuse {{ {member} }}");

    [Theory]
    [InlineData("RYK003", "public closed partial record Cart(CartId Id)", "public abstract partial record Cart(CartId Id)")]
    [InlineData("RYK003", "public closed partial record Cart(CartId Id)\n{", "public closed partial record Cart(CartId Id)\n{ public sealed record Loose(int Number);")]
    [InlineData("RYK003", ", DateTimeOffset At) : Cart(Id);", ", DateTimeOffset At) : Cart(CartId.New());")]
    [InlineData("RYK003", "[Entity] public sealed partial record Item(ItemId Id, Name", "[Entity] public sealed partial record Item(Name")]
    [InlineData("RYK004", "public sealed record Note(string Text);", "public sealed record Note(string Text) { public string Text2 { get; set; } = \"\"; }")]
    [InlineData("RYK004", "public sealed record Note(string Text);", "public sealed record Note(List<string> Text);")]
    [InlineData("RYK004", "ImmutableArray<Note> Notes", "ImmutableArray<Note> Notes, int[] More", "[], [], null)", "[], [], [], null)")]
    [InlineData("RYK005", "public closed partial record Cart(CartId Id)\n{", "public closed partial record Cart(CartId Id)\n{ public sealed partial record Lost(CartId Id) : Cart(Id);")]
    [InlineData("RYK005", "public closed partial record Cart(CartId Id)\n{", "public closed partial record Cart(CartId Id)\n{ public static Open Leak(CartId id) => new(id, [], [], null);")]
    [InlineData("RYK005", "public static Decision<Open> Start(", "private static Decision<Open> Start(")]
    [InlineData("RYK005", "public closed partial record Cart(CartId Id)\n{", "public closed partial record Cart(CartId Id)\n{ public static Decision<Removed<Shipping.Waiting>> Drop(Shipping.Waiting other) => new Error.NotFound(\"it\");")]
    // Something could still happen to it, and that would start it again.
    [InlineData("RYK005", "[On] public Decision<Packed> Pack(", "public Decision<Removed<Waiting>> Forget() => this.AsRemoved();\n[On] public Decision<Packed> Pack(")]
    [InlineData("RYK008", "NonEmpty<Item> Items, DateTimeOffset At)", "NonEmpty<Item> Items, DateTimeOffset At, string Limit)", "items, at)", "items, at, \"\")")]
    [InlineData("RYK008", "NonEmpty<Item> Items, DateTimeOffset At)", "NonEmpty<Item> Items, DateTimeOffset At, int Version)", "items, at)", "items, at, 1)")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name? Room, CartId? Beside, DayOfWeek? Day, int? Row);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row, Note Note);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row, System.Collections.Immutable.ImmutableArray<int> Rows);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row, Berth? Inner);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row) { public int Extra { get; init; } }")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row, int row);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row, int @class);")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "public abstract record Base; [Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row) : Base;")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "ShelfId Id, Berth Place, Berth? Next)", "ShelfId Id, Berth Place, Berth? Next, int PlaceRow)", "place, null)", "place, null, 1)")]
    [InlineData("RYK008", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "ShelfId Id, Berth Place, Berth? Next)", "ShelfId Id, Berth Place, Berth? Next, Berth? State)", "place, null)", "place, null, null)")]
    // JSON would drop what a derived record adds, and could not create an abstract one again.
    [InlineData("RYK008", "public sealed record Note(string Text);", "public abstract record Note(string Text);", "[new Violation(\"notes\", \"Too many.\")]", "[]", "IReadOnlyList<Note>? Notes", "IReadOnlyList<string>? Notes")]
    [InlineData("RYK008", "public sealed record Note(string Text);", "public interface INote; public sealed record Note(string Text, INote? Inner = null);", "IReadOnlyList<Note>? Notes", "IReadOnlyList<string>? Notes")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, object? Extra = null)")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, (int Width, int Height) Size = default)")]
    [InlineData("RYK008", "static partial class CheckLimits\n{", "static partial class CheckLimits\n{ public sealed record Args(object What);", "Every = \"01:00:00\"", "")]
    // Rows hold the parameters, so anything else would be gone when the aggregate is loaded.
    [InlineData("RYK008", "int? Limit) : Cart(Id)\n    {", "int? Limit) : Cart(Id)\n    {\n        public string? Remark { get; init; }")]
    [InlineData("RYK008", "public closed partial record Cart(CartId Id)\n{", "public closed partial record Cart(CartId Id)\n{ private string? Remark { get; init; }")]
    [InlineData("RYK008", "public static Item Create(Name name", "public string? Color { get; init; }\n    public static Item Create(Name name")]
    // Written as JSON, but not as a whole, or not readable again.
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, System.Numerics.BigInteger Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, System.Index Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, System.Numerics.Vector2 Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, System.Net.IPAddress Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, System.Collections.Immutable.ImmutableStack<int> Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Point Extra)", "public interface IClockFace;", "public interface IClockFace; public readonly struct Point { public readonly int X; public Point(int x) => X = x; }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Point Extra)", "public interface IClockFace;", "public interface IClockFace; public readonly struct Point { public Point(int x) => X = x; public int X { get; } }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed class Place { public Place() { } public Place(string city) => City = city; public string City { get; } = \"\"; }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed class Place(string label) { public string City { get; } = label; }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed record Place(string City, int Zip) { public Place(string city) : this(city, 0) { } }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, NonEmpty<object> Extra)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, int UserID, int UserId)", "public interface IClockFace;", "public interface IClockFace; ")]
    [InlineData("RYK008", "record Shipped(CartId CartId);", "record Shipped(CartId CartId) { public Shipped(string cart) : this(CartId.New()) { } }")]
    // The serializer matches parameters with public properties of exactly the same type, and does not add to a list.
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed class Place(IEnumerable<string> names) { public System.Collections.Immutable.ImmutableArray<string> Names { get; } = [.. names]; }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed class Place(int? zip) { public int Zip { get; } = zip ?? 0; }")]
    [InlineData("RYK008", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, Place Extra)", "public interface IClockFace;", "public interface IClockFace; public sealed class Place(string city) { private readonly string city = city; public string Shown => city; }")]
    [InlineData("RYK008", "static partial class CheckLimits\n{", "static partial class CheckLimits\n{ public sealed record Args(int Number) { public List<string> Tags { get; } = []; }", "[Job(\"limits\", Every = \"01:00:00\"), Watched]", "[Job(\"limits\")]")]
    // Two tables of the same name, or two row classes.
    [InlineData("RYK008", "public interface IClockFace;", "public interface IClockFace; [Aggregate] public closed partial record Job(CartId Id) { public static Decision<Open> Start(CartId id) => new Open(id); public sealed partial record Open(CartId Id) : Job(Id); }")]
    [InlineData("RYK008", "public interface IClockFace;", "public interface IClockFace; [Aggregate] public closed partial record CartItem(CartId Id) { public static Decision<Open> Start(CartId id) => new Open(id); public sealed partial record Open(CartId Id) : CartItem(Id); }")]
    // Both columns would have the same name.
    [InlineData("RYK008", "int? Limit) : Cart(Id)", "int? Limit, int UserID, int UserId) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, 1, 2)")]
    [InlineData("RYK008", "int? Limit) : Cart(Id)", "int? Limit, int ID) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, 1)")]
    [InlineData("RYK008", "int? Limit) : Cart(Id)", "int? Limit, int State_version) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, 1)")]
    // Generated code could not name it.
    [InlineData("RYK008", "int? Limit) : Cart(Id)", "int? Limit, string @class) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, \"\")")]
    [InlineData("RYK008", "record Item(ItemId Id, Name Name, Amount Amount)", "record Item(ItemId Id, Name Name, Amount Amount, int Position)", "ItemId.New(), name, amount)", "ItemId.New(), name, amount, 1)")]
    [InlineData("RYK008", "record Item(ItemId Id, Name Name, Amount Amount)", "record Item(ItemId Id, Name Name, Amount Amount, int ParentId)", "ItemId.New(), name, amount)", "ItemId.New(), name, amount, 1)")]
    [InlineData("RYK008", "record Item(ItemId Id, Name Name, Amount Amount)", "record Item(ItemId Id, Name Name, Amount Amount, int UserID, int UserId)", "ItemId.New(), name, amount)", "ItemId.New(), name, amount, 1, 1)")]
    [InlineData("RYK008", "record Item(ItemId Id, Name Name, Amount Amount)", "record Item(ItemId Id, Name Name, Amount Amount, int @event)", "ItemId.New(), name, amount)", "ItemId.New(), name, amount, 1)")]
    // Only a stamped row has these columns.
    [InlineData("RYK008", "[Aggregate]", "[Aggregate(Stamped = true)]", "int? Limit) : Cart(Id)", "int? Limit, DateTimeOffset? CreatedAt) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, null)")]
    [InlineData("RYK008", "[Aggregate]", "[Aggregate(Stamped = true)]", "int? Limit) : Cart(Id)", "int? Limit, DateTimeOffset? Updated_at) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, null)")]
    [InlineData("RYK008", "record Here(CartId Id) : Visit(Id)", "record Here(CartId Id, DateTimeOffset? EndedAt) : Visit(Id)", "=> new Here(closed.CartId)", "=> new Here(closed.CartId, default)")]
    [InlineData("RYK008", "record Here(CartId Id) : Visit(Id)", "record Here(CartId Id, DateTimeOffset? Ended_at) : Visit(Id)", "=> new Here(closed.CartId)", "=> new Here(closed.CartId, default)")]
    // The table and the class of the steps.
    [InlineData("RYK008", "record Here(CartId Id) : Visit(Id)", "record Here(CartId Id, EntityList<Item> History) : Visit(Id)", "=> new Here(closed.CartId)", "=> new Here(closed.CartId, [])")]
    [InlineData("RYK008", "public interface IClockFace;", "public interface IClockFace; [Id] public readonly partial record struct PastId; [Aggregate] public closed partial record VisitHistory(PastId Id) { public static Decision<Only> Start(PastId id) => new Only(id); public sealed partial record Only(PastId Id) : VisitHistory(Id); }")]
    public Task Domain(string id, params string[] changes) => Fails(id, Change(changes));

    [Theory]
    [InlineData("RYK009", "[Module(\"shop\")]", "")]
    [InlineData("RYK009", "[Module(\"shop\")]", "[Module(\"other\")] public static partial class OtherModule; [Module(\"shop\")]")]
    [InlineData("RYK009", "public interface IClockFace;", "public interface IClockFace; public sealed partial class More(DbContextOptions<More> options) : ModuleDbContext(options);")]
    [InlineData("RYK010", "[Feature(Verb.Post, \"/carts/{id}/items\"), Public]", "[Feature(Verb.Get, \"/carts/{id}/items\"), Public]")]
    // OpenAPI describes the defaults of a body as JSON, which has no way to write these.
    [InlineData("RYK010", "IReadOnlyList<Note>? Notes);", "IReadOnlyList<Note>? Notes, DateOnly Last = default);")]
    [InlineData("RYK010", "IReadOnlyList<Note>? Notes);", "IReadOnlyList<Note>? Notes, double Most = double.PositiveInfinity);")]
    [InlineData("RYK010", "IReadOnlyList<Note>? Notes);", "IReadOnlyList<Note>? Notes, Part? Part = null); public sealed record Part(float Size = float.NaN);")]
    // A request could not set it.
    [InlineData("RYK010", "record Query(CartId Id);", "record Query(CartId Id) { public int? Page { get; init; } }")]
    [InlineData("RYK010", "\"/carts/{id}/items\"", "\"/carts/{cart}/items\"")]
    [InlineData("RYK010", "\"/carts/{id}/items\"", "\"/carts/{id/items\"")]
    [InlineData("RYK010", "\"/carts/{id}/items\"", "\"carts/{id}/items\"")]
    [InlineData("RYK010", "[Load<Holding>] Cart.Open cart", "[Load<Holding>] Cart.Done cart")]
    [InlineData("RYK010", "[Load<Holding>] Cart.Open cart", "[Load<Limited>] Cart.Open cart")]
    [InlineData("RYK010", "static Limited Least() => new(5);", "static Limited Least() => new(5); static Limited More() => new(6);")]
    [InlineData("RYK010", "[Load<Limited>(Max = 10)]", "[Load<Limited>]")]
    [InlineData("RYK010", "static Decision<Cart.Open> Handle() =>", "static Decision<Cart.Open> Manage() =>")]
    [InlineData("RYK010", "record Shipped(CartId CartId)", "record Shipped(CartId CartId, CartId Other)")]
    [InlineData("RYK010", "After = \"1.00:00:00\"", "After = \"soon\"")]
    [InlineData("RYK010", "At = nameof(Until)", "At = \"Never\"")]
    [InlineData("RYK010", "At = nameof(Until)", "At = nameof(Id)")]
    [InlineData("RYK010", "At = nameof(Until)", "At = nameof(Until), After = \"1.00:00:00\"")]
    [InlineData("RYK010", "At = nameof(Until))] public Decision<Over> Lose()", "At = nameof(Until))] public Decision<Over> Lose(Signed signed)")]
    [InlineData("RYK010", "[On] public static Decision<Waiting> Begin(", "[On(At = \"Id\")] public static Decision<Waiting> Begin(")]
    // A TimeSpan reads both as days.
    [InlineData("RYK010", "After = \"1.00:00:00\"", "After = \"24:00:00\"")]
    [InlineData("RYK010", "After = \"1.00:00:00\"", "After = \"30\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Every = \"24:00:00\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Every = \"30\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Every = \"00:00:00\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Cron = \"often\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Cron = \"99 99 * * *\"")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Cron = \"0 3 * * FOO\"")]
    [InlineData("RYK010", "Require<MayClose>, Timed] public static partial class CloseCart", "Require<ClockFace>] public static partial class CloseCart")]
    // What says which jobs are meant has to be there, and always look the same.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Cart\")] public static partial class Nag { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"cart\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Cart\")] public static partial class Nag { public sealed record Args(CartId? Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Text\")] public static partial class Nag { public sealed record Args(string? Text); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"At\")] public static partial class Nag { public sealed record Args(DateTimeOffset At); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Rate\")] public static partial class Nag { public sealed record Args(decimal Rate); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Carts\")] public static partial class Nag { public sealed record Args(IReadOnlyList<CartId> Carts); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Unique = true)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", UniqueFor = \"01:00:00\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Cart\", UniqueFor = \"60\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Key = \"Cart\", UniqueFor = \"00:00:00\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", ExpiresAfter = \"24:00:00\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", ExpiresAfter = \"01:00:00\")] public static partial class Nag { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", TimeZone = \"Europe/Berlin\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Every = \"01:00:00\", TimeZone = \"Europe/Berlin\")] public static partial class Nag { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Cron = \"0 6 * * *\", TimeZone = \" \")] public static partial class Nag { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Timeout = \"60\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Timeout = \"50.00:00:00\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 1)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(IReadOnlyList<Args> batch) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 0)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(IReadOnlyList<Args> batch, Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(IReadOnlyList<Args> batch, IReadOnlyList<Args> others) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Queue = \"slow\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(IReadOnlyList<Args> batch) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10, Key = \"Cart\", UniqueFor = \"01:00:00\")] public static partial class Nag { public sealed record Args(CartId Cart); static void Handle(IReadOnlyList<Args> batch) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(CartId Cart); static Decision<Cart.Open> Handle(IReadOnlyList<Args> batch, [Load] Cart.Open cart) => cart.Add(cart.Items[0]); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(int Least); static Decision<Cart.Open> Handle(IReadOnlyList<Args> batch, [Load<Limited>] Cart.Open cart) => cart.Add(cart.Items[0]); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"nag\", Batch = 10)] public static partial class Nag { public sealed record Args(CartId Cart); static Limited Least() => new(5); static IEnumerable<Decision<Cart.Open>> Handle(IReadOnlyList<Args> batch, [Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts) => []; }")]
    [InlineData("RYK010", "[Event(\"shop.closed\")]", "[Event(\"shop.closed\", Key = \"Cart\")]")]
    [InlineData("RYK010", "[Event(\"shop.closed\")]", "[Event(\"shop.closed\", Key = \"At\")]")]
    // The part about a state that is not loaded would never be asked.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed class Both : IPolicy, IPolicy<CloseCart.Command, Cart.Done> { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); public ValueTask<bool> Allows(ICurrentUser user, CloseCart.Command message, Cart.Done state, CancellationToken token) => new(true); }", "Require<MayClose>", "Require<Both>")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed class Both : IPolicy, IPolicy<CloseCart.Command, Cart> { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); public ValueTask<bool> Allows(ICurrentUser user, CloseCart.Command message, Cart state, CancellationToken token) => new(true); }", "Require<MayClose>", "Require<Both>")]
    // A policy for any message only counts if every loaded state of its aggregate is one that it decides about.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed class Any : IPolicy, IPolicy<object, Cart.Done> { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); public ValueTask<bool> Allows(ICurrentUser user, object message, Cart.Done state, CancellationToken token) => new(true); }", "Require<MayClose>", "Require<Any>")]
    [InlineData("RYK010", "[Module(\"shop\")]", "[Module(\"shop\"), Require<MayClose>]")]
    [InlineData("RYK010", "[Module(\"shop\")]", "[Module(\"shop\"), Require<Mixed>]", "public interface IClockFace;", "public interface IClockFace; public sealed class Mixed : IPolicy, IPolicy<CloseCart.Command> { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); public ValueTask<bool> Allows(ICurrentUser user, CloseCart.Command message, CancellationToken token) => new(true); }")]
    [InlineData("RYK012", "[Module(\"shop\")]", "[Module(\"shop\"), Public]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Late { public sealed record Command(CartId Id); static (AllOrNothing<Cart.Open>, int) Handle(Command command, [Load] Cart.Open cart) => (new[] { cart.Add(cart.Items[0]) }.AllOrNothing(), 1); }")]
    // A policy cannot decide about something that may not be there.
    [InlineData("RYK010", "[Load<Holding>] Cart.Open cart, TimeProvider clock) => cart.Close(", "[Load<Holding>] Cart.Open? cart, TimeProvider clock) => cart!.Close(")]
    [InlineData("RYK010", "[Load(Key = \"From\")]", "[Load(Key = \"From\", Version = \"Nothing\")]")]
    [InlineData("RYK010", "[Load(Key = \"From\")]", "[Load(Key = \"From\", Version = \"Id\")]")]
    [InlineData("RYK010", "Amount? Amount, IReadOnlyList<Note>? Notes)", "Amount? Amount, IReadOnlyList<Note>? Notes, long Version)", "Handle(Command command, [Load] Cart.Open cart) =>", "Handle(Command command, [Load(Version = \"Version\")] Cart.Open? cart) =>", "cart.Add(Item", "cart!.Add(Item")]
    [InlineData("RYK010", "[Load<Limited>(Max = 10)]", "[Load<Limited>(Max = 10, Version = \"Version\")]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"late\")] public static partial class Late { public sealed record Args(CartId Id, long Version); static Decision<Cart.Open> Handle(Args args, [Load(Version = \"Version\")] Cart.Open cart) => cart.Add(cart.Items[0]); }")]
    [InlineData("RYK010", "[Load(Key = \"From\")]", "[Load(Key = \"Nothing\")]")]
    [InlineData("RYK010", "[Load(Key = \"From\")]", "[Load]")]
    [InlineData("RYK010", "Respond(Cart.Open cart, Cart.Done other) => new(cart.Id, other.At)", "Respond(Cart.Open cart) => new(cart.Id, default)")]
    // A task, or a result, would itself be sent as the response.
    [InlineData("RYK010", "static Response Respond(Cart.Open cart) => new(cart.Id);", "static Task<Response> Respond(Cart.Open cart) => Task.FromResult(new Response(cart.Id));")]
    [InlineData("RYK010", "static Response Respond(Cart.Open cart) => new(cart.Id);", "static ValueTask<Response> Respond(Cart.Open cart) => new(new Response(cart.Id));")]
    [InlineData("RYK010", "static Response Respond(Cart.Open cart) => new(cart.Id);", "static Result<Response> Respond(Cart.Open cart) => new Response(cart.Id);")]
    [InlineData("RYK010", "static Response Respond(Cart.Open cart) => new(cart.Id);", "static void Respond(Cart.Open cart) { }")]
    // Only one of them would ever be called, and an event finds its workflow before anyone knows the state.
    [InlineData("RYK010", "[On] public static Decision<Waiting> Begin(", "[On] public static Decision<Waiting> Start(Closed closed) => new Waiting(closed.CartId);\n[On] public static Decision<Waiting> Begin(")]
    [InlineData("RYK010", "[On] public Decision<Over> Arrive(", "[On] public Decision<Over> Again(Shipped shipped) => new Over(Id);\n[On] public Decision<Over> Arrive(")]
    [InlineData("RYK010", "record Signed(CartId CartId)", "record Signed(CartId CartId, CartId Other)", "[On] public Decision<Packed> Pack(", "[On(Key = \"Other\")] public Decision<Over> Skip(Signed signed) => new Over(Id);\n[On] public Decision<Packed> Pack(", "[On] public Decision<Over> Sign(", "[On(Key = \"CartId\")] public Decision<Over> Sign(")]
    [InlineData("RYK010", "Every = \"01:00:00\"", "Cron = \"0 0 31 2 *\"")]
    // Decisions of a list commit one by one, and the cart could change in between.
    [InlineData("RYK010", "static Decision<Cart.Open> Handle(Command command, [Load] Cart.Open cart) =>\n        command.Amount is { } amount ? cart.Add(Item.Create(command.Name, amount)) : new DomainError(\"none\", \"None.\");", "static IEnumerable<Decision<Cart.Open>> Handle(Command command, [Load] Cart.Open cart) => [];")]
    // The other feature would commit on its own, in the middle of this one.
    [InlineData("RYK010", "static Decision<Cart.Open> Handle() =>", "static Decision<Cart.Open> Handle(AddItem.Handler other) =>")]
    [InlineData("RYK010", "IClockFace face, IJobScheduler jobs)", "IClockFace face, AddItem.Handler other)")]
    // The policy would see the one cart, but not those in the list.
    [InlineData("RYK010", "[Load<Holding>] Cart.Open cart, TimeProvider clock", "[Load<Holding>] Cart.Open cart, [Load<Limited>(Max = 5)] IReadOnlyList<Cart.Open> others, TimeProvider clock", "record Command(CartId Id, Name Name);", "record Command(CartId Id, Name Name, int Least);")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Elsewhere { [On] public static partial class Announce { static void Handle(Closed closed) { } } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"limits\")] public static partial class More { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Event(\"shop.closed\")] public sealed partial record ClosedAgain(CartId CartId);")]
    [InlineData("RYK010", "[Feature(Verb.Post, \"/carts/{id}/close\")", "[Feature(Verb.Post, \"/Carts/{cart}/items/\")", "record Command(CartId Id, Name Name);", "record Command(CartId Cart, CartId Id, Name Name);")]
    // JSON would leave out what a derived record adds, whatever a tuple or field holds, and say 200 for any result.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public abstract record Response(string Name); public sealed record Circle(string Name, int Radius) : Response(Name); static Response Handle() => new Circle(\"c\", 1); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public closed record Response; public sealed record Circle(int Radius) : Response; static async Task<Result<Response>> Handle() { await Task.Yield(); return new Circle(1); } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public interface IShape; public sealed record Response(IReadOnlyList<IShape> Shapes); static Response Handle() => new([]); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static (int Width, int Height) Handle() => (1, 2); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static IReadOnlyList<(int Width, int Height)> Handle() => []; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public sealed class Response { public int Width = 1; } static Response Handle() => new(); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static Microsoft.AspNetCore.Http.IResult Handle() => Microsoft.AspNetCore.Http.Results.Ok(); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static System.IO.Stream Handle() => System.IO.Stream.Null; }")]
    // There is no response to send.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static string? Handle() => null; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static async Task<Result<int?>> Handle() { await Task.Yield(); return 1; } }")]
    [InlineData("RYK010", "public sealed record Response(CartId Id);\n    static Decision<Cart.Open> Handle()", "public closed record Response(CartId Id); public sealed record More(CartId Id, int Number) : Response(Id);\n    static Decision<Cart.Open> Handle()", "static Response Respond(Cart.Open cart) => new(cart.Id);", "static Response Respond(Cart.Open cart) => new More(cart.Id, 1);")]
    // The serializer cannot create it, and would say so only when a request comes.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public closed record Shape; public sealed record Circle(int Radius) : Shape; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(Shape Shape); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public closed record Shape; public sealed record Circle(int Radius) : Shape; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(Dictionary<string, Shape>? Shapes); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public abstract record Shape; public sealed record Outer(IReadOnlyList<Shape> Shapes); [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(Outer Outer); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command((int Width, int Height) Size); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(System.IO.Stream File); static int Handle(Command command) => 1; }")]
    // A request has it once, in one place, and as something that fits there.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Bad { public sealed record Command([Header(\"X-A\")] string A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Header(\"X-A\"), Cookie(\"a\")] string A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Header(\"X A\")] string A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Cookie(\"\")] string A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Header(\"X-A\")] string A, [Header(\"x-a\")] string B); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Cookie(\"a\")] IReadOnlyList<string> A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Header(\"X-A\")] System.Uri A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{a}\"), Public] public static partial class Bad { public sealed record Command([Header(\"X-A\")] string A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed record Outer([Header(\"X-A\")] string A);")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"bad\")] public static partial class Bad { public sealed record Args([RawBody] byte[] Body); static void Handle(Args args) { } }")]
    // A form has texts and files.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Form = true), Public] public static partial class Bad { public sealed record Command(string Name, IReadOnlyDictionary<string, int> Counts); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command(Microsoft.AspNetCore.Http.IFormFile File, System.Uri Where); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command(IReadOnlyList<IReadOnlyList<Microsoft.AspNetCore.Http.IFormFile>> Files); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{file}\"), Public] public static partial class Bad { public sealed record Command(Microsoft.AspNetCore.Http.IFormFile File); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { public sealed record Query(Microsoft.AspNetCore.Http.IFormFile File); static int Handle(Query query) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Form = true), Public] public static partial class Bad { public sealed record Command(string Name, [RawBody] byte[] Body); static int Handle(Command command) => 1; }")]
    // The body is there once, and as it was sent.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([RawBody] byte[] One, [RawBody] byte[] Other); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([RawBody] int Body); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([RawBody] System.IO.Stream? Body); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([RawBody] byte[] Body, System.Uri Where); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { public sealed record Query([RawBody] byte[] Body); static int Handle(Query query) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Query, \"/x\", Form = true), Public] public static partial class Bad { public sealed record Query(string Name); static int Handle(Query query) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Query, \"/x/{id}\"), Public] public static partial class Bad { public sealed record Command(CartId Id); static Decision<Cart.Open> Handle(Command command) => Cart.Start(command.Id); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Query, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { public sealed record Command([RawBody] System.IO.Stream Body); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{id}\", RetryOnConflict = 3), Public] public static partial class Bad { public sealed record Command(CartId Id, [RawBody] System.IO.Stream Body); static int Handle(Command command, [Load] Cart.Open cart) => 1; }")]
    // Only a request can leave something out.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { public sealed record Query(Change<int> Number); static int Handle(Query query) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Patch, \"/x/{number}\"), Public] public static partial class Bad { public sealed record Command(Change<int> Number); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Form = true), Public] public static partial class Bad { public sealed record Command(Change<int> Number); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command([Header(\"X-A\")] Change<int> A); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { public sealed record Command(IReadOnlyDictionary<string, Change<int>> Numbers); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { public sealed record Response(Change<int> Number); static Response Handle() => new(1); }")]
    [InlineData("RYK008", "public interface IClockFace;", "public interface IClockFace; [Job(\"bad\")] public static partial class Bad { public sealed record Args(Change<int> Number); static void Handle(Args args) { } }")]
    // There is nothing to send one by one, or nobody to send it to.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Stream = StreamFormat.JsonLines), Public] public static partial class Bad { static IReadOnlyList<int> Handle() => []; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Stream = StreamFormat.JsonLines)] public static partial class Bad { static IAsyncEnumerable<int> Handle() => null!; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Stream = StreamFormat.JsonLines), Public] public static partial class Bad { static IAsyncEnumerable<int> Handle() => null!; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Stream = StreamFormat.JsonLines), Public] public static partial class Bad { static IAsyncEnumerable<System.Net.ServerSentEvents.SseItem<int>> Handle() => null!; }")]
    // Nothing was created, or nobody would learn where.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { static Created<int> Handle() => new(\"/x/1\", 1); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Bad { static Accepted Handle() => new(); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Bad { static FileAnswer Handle() => FileAnswer.From(new byte[1], \"a/b\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Bad { static FileAnswer Handle() => FileAnswer.From(new byte[1], \"a/b\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { public sealed record Response(FileAnswer File); static Response Handle() => null!; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Bad { static IReadOnlyList<FileAnswer> Handle() => []; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Stream = StreamFormat.JsonLines), Public] public static partial class Bad { static FileAnswer Handle() => FileAnswer.From(new byte[1], \"a/b\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { static Created<IDictionary<string, object>> Handle() => null!; }")]
    // Generated code could not call or name these.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(int UserID, int UserId); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public sealed record Response(int UserID, string UserId); static Response Handle() => new(1, \"\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static System.Numerics.BigInteger Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static int[,] Handle() => new int[1, 1]; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Require<Nobody>] public static partial class Look { private sealed class Nobody : IPolicy { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(false); } static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static partial class Outer { [Feature] private static partial class Look { static int Handle() => 1; } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look { sealed record Command(int Number); static int Handle(Command command) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look { sealed record Response(int Number); static Response Handle() => new(1); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"look\")] public static partial class Look { sealed record Args(int Number); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look { static T Handle<T>() => default!; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look<T> { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Service] public sealed class Store<T>;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Service] public abstract class Store;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Outer { [Service] private sealed class Store; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Id] public readonly partial record struct @event;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Aggregate] public closed partial record @event(CartId Id) { public static Decision<Open> Start(CartId id) => new Open(id); public sealed partial record Open(CartId Id) : @event(Id); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Aggregate] public closed partial record Trolley(CartId Id) { public static Decision<@new> Start(CartId id) => new @new(id); public sealed partial record @new(CartId Id) : Trolley(Id); }")]
    // Generated code could not create the behavior for this feature.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public interface IAudited; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : IAudited { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number); public sealed record Response(string Text); static Response Handle(Command command) => new(\"\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : struct { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number); public sealed record Response(string Text); static Response Handle(Command command) => new(\"\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull, new() { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number); public sealed record Response(string Text); static Response Handle(Command command) => new(\"\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public interface IAsk<T>; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : IAsk<TR> { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number) : IAsk<int>; static string Handle(Command command) => \"\"; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : class { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public interface IAudited; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : IAudited { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); }", "[Module(\"shop\")]", "[Module(\"shop\"), Wrap]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IDisposable where TR : notnull  { public void Dispose() { } public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number); public sealed record Response(string Text); static Response Handle(Command command) => new(\"\"); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Hidden { [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; private sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull  { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } } [Feature, Hidden.Wrap] public static partial class Look { public sealed record Command(int Number); public sealed record Response(string Text); static Response Handle(Command command) => new(\"\"); }")]
    [InlineData("RYK012", "[Feature(Verb.Post, \"/carts\"), Public]", "[Feature(Verb.Post, \"/carts\")]")]
    [InlineData("RYK012", "[Feature(Verb.Post, \"/carts\"), Public]", "[Feature(Verb.Post, \"/carts\"), Public, Require<SignedIn>]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a\"), Require<SignedIn>] public static class Group; [Feature(Group = typeof(Group))] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Group; [Feature(Verb.Get, \"/x\", Group = typeof(Group)), Public] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Group = typeof(int[])), Public] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"a\"), Require<SignedIn>] public static class Group;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a/{id}\"), Require<SignedIn>] public static class Group;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a\"), Require<MayClose>] public static class Group;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a\")] public static class Group<T>;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Outer { [FeatureGroup(\"/a\")] private static class Group; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/back/carts/count\"), Public] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/CARTS/count\", Group = typeof(BackOffice))] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK012", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a\"), Public] public static class Group;")]
    [InlineData("RYK012", "public interface IClockFace;", "public interface IClockFace; [FeatureGroup(\"/a\")] public static class Group; [Feature(Verb.Get, \"/x\", Group = typeof(Group))] public static partial class Bad { static int Handle() => 1; }")]
    [InlineData("RYK012", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Group = typeof(BackOffice)), Public, Require<SignedIn>] public static partial class Bad { static int Handle() => 1; }")]
    // [Public] lets everyone in, whatever ASP.NET Core is asked to check.
    [InlineData("RYK012", "[Feature(Verb.Post, \"/carts\"), Public]", "[Feature(Verb.Post, \"/carts\"), Public, Microsoft.AspNetCore.Authorization.Authorize]")]
    [InlineData("RYK012", "[Feature(Verb.Post, \"/carts\"), Public]", "[Feature(Verb.Post, \"/carts\"), Microsoft.AspNetCore.Authorization.Authorize]")]
    [InlineData("RYK012", "static Decision<Cart.Open> Handle() =>", "[Microsoft.AspNetCore.Authorization.Authorize] static Decision<Cart.Open> Handle() =>")]
    [InlineData("RYK013", "Pattern = \"^[a-z]+$\"", "Pattern = \"^[a-z+$\"")]
    [InlineData("RYK013", "MaxLength = 10,", "MaxLength = 10, MinLength = 11,")]
    [InlineData("RYK013", "MaxLength = 10,", "MaxLength = 10, Min = 1,")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<int>(Min = 1, MaxLength = 3)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<int>(Min = 1, Max = 0)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<int>(Min = double.NaN)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<int>(Min = 3e9)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<decimal>(Min = 1e300)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<decimal>(Max = -1e300)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<byte>(Max = -1)]")]
    [InlineData("RYK013", "[Value<int>(Min = 1)]", "[Value<Note>]")]
    [InlineData("RYK011", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);")]
    [InlineData("RYK011", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row) { public bool IsHigh => Row > 3; }", "shelf.Next.Row > 1", "shelf.Next.IsHigh")]
    [InlineData("RYK011", "cart => cart.Limit > Least", "cart => cart.GetHashCode() > Least")]
    [InlineData("RYK011", "item => item.Name == Name", "item => item.Name.Value.Trim() == Name.Value")]
    [InlineData("RYK011", "item => item.Name == Name", "item => string.IsNullOrEmpty(item.Name.ToString())")]
    // What is looked for may come from the candidate, but not what it is looked for in, and SQL compares only one way.
    [InlineData("RYK011", "item => item.Name == Name", "item => new[] { item.Name }.Contains(Name)")]
    [InlineData("RYK011", "item => item.Name == Name", "item => new[] { Name }.Contains(item.Name, EqualityComparer<Name>.Default)")]
    // The names of an enum are stored, and they sort differently.
    [InlineData("RYK011", "public interface IClockFace;", "public interface IClockFace; public enum Rank { Low, High }", "int? Limit) : Cart(Id)", "int? Limit, Rank Rank, Rank? Other) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, Rank.Low, null)", "cart => cart.Limit > Least", "cart => cart.Rank > Rank.Low")]
    [InlineData("RYK011", "public interface IClockFace;", "public interface IClockFace; public enum Rank { Low, High }", "int? Limit) : Cart(Id)", "int? Limit, Rank Rank, Rank? Other) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, Rank.Low, null)", "cart => cart.Limit > Least", "cart => Rank.High <= cart.Other")]
    [InlineData("RYK011", "public interface IClockFace;", "public interface IClockFace; public enum Rank { Low, High }", "int? Limit) : Cart(Id)", "int? Limit, Rank Rank, Rank? Other) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, Rank.Low, null)", "cart => cart.Limit > Least", "cart => (int)cart.Rank == Least")]
    [InlineData("RYK011", "public interface IClockFace;", "public interface IClockFace; public enum Rank { Low, High }", "int? Limit) : Cart(Id)", "int? Limit, Rank Rank, Rank? Other) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, Rank.Low, null)", "cart => cart.Limit > Least", "cart => (cart.Rank & Rank.High) != 0")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\", Queue = \" \")] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "static IEnumerable<Violation> Validate(Command command)", "static IEnumerable<string> Validate(Command command)", "[new Violation(\"notes\", \"Too many.\")]", "[]")]
    [InlineData("RYK011", "Expression<Func<Cart.Open, bool>> Criteria() => cart => cart.Limit > Least", "Expression<Func<string, bool>> Criteria() => text => text.Length > Least", "[Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts", "")]
    // What to do about a failure has to be clear before anything fails.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<TimeoutException>(Reaction.Pause)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<TimeoutException>(Reaction.Pause, For = \"soon\")] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<TimeoutException>(Reaction.Skip, For = \"00:01:00\")] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<TimeoutException>(Reaction.Skip), OnError<TimeoutException>(Reaction.GiveUp)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError(\"a\", Reaction.Skip), OnError(\"a\", Reaction.GiveUp)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError(\" \", Reaction.Skip)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<TimeoutException>((Reaction)7)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\"), OnError<Tick.Odd>(Reaction.Skip)] public static partial class Tick { sealed class Odd : Exception; static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature, OnError<TimeoutException>(Reaction.Skip)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Service, OnError(\"a\", Reaction.Skip)] public static partial class Tick { public static int One => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\")] public static partial class Tick { static void Handle() { } static string GaveUp(Failure failure) => \"\"; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\")] public static partial class Tick { static void Handle() { } static IEvent? GaveUp(int number) => null; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\")] public static partial class Tick { static void Handle() { } static IEvent? GaveUp(Failure failure, Failure other) => null; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"tick\")] public static partial class Tick { static void Handle() { } static IEvent? GaveUp() => null; static IEvent? GaveUp(Failure failure) => null; }")]
    [InlineData("RYK010", "OnError(\"conflict\", Reaction.Retry)", "OnError(\"conflict\", Reaction.Pause)")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Tick { static int Handle() => 1; static IEvent? GaveUp(Failure failure) => null; }")]
    [InlineData("RYK010", "public closed partial record Shipping(CartId Id)\n{", "public closed partial record Shipping(CartId Id)\n{\n    static IEvent? GaveUp(Failure failure) => null;")]
    // Nothing would ever be tried again, or some of it twice.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(RetryOnConflict = 0)] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", RetryOnConflict = 3), Public] public static partial class Tick { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(RetryOnConflict = 3)] public static partial class Tick { static IEnumerable<Decision<Cart.Open>> Handle() => []; }")]
    // A key needs a caller, a request that brings it, and one commit that it belongs to.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Idempotent = true)] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true), Public] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static IEnumerable<Decision<Cart.Open>> Handle(Command command) => []; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true, KeepFor = \"24h\"), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", Idempotent = true), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static IDictionary<string, object> Handle(Command command) => null!; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", KeepFor = \"01:00:00\"), Require<SignedIn>] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    // Nothing to ask before, or no way to ask.
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(ValidateOnly = true)] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", ValidateOnly = true), Public] public static partial class Bad { public sealed record Command(int Number); static Result Handle(Command command) => Result.Ok; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\", ValidateOnly = true), Public] public static partial class Bad { public sealed record Command(bool ValidateOnly); static Result Handle(Command command) => Result.Ok; }")]
    // A header that nothing reads, compares or sends.
    [InlineData("RYK010", "long? Version);\n    static IEnumerable<Violation> Validate(Command command, IClockFace clock)", "int? Version);\n    static IEnumerable<Violation> Validate(Command command, IClockFace clock)")]
    [InlineData("RYK010", "[Load(IfMatch = nameof(Command.Version))]", "[Load(Version = nameof(Command.Version), IfMatch = nameof(Command.Version))]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{id}\"), Public] public static partial class Bad { public sealed record Command(CartId Id, CartId From, long One, long Other); static int Handle(Command command, [Load(Key = \"Id\", IfMatch = \"One\")] Cart.Open cart, [Load(Key = \"From\", IfMatch = \"Other\")] Cart.Open other) => 1; }")]
    [InlineData("RYK010", "/carts/{id}/item", "/carts/{version}/item")]
    [InlineData("RYK010", "[Feature(Verb.Put, \"/carts/{id}/item\", RetryOnConflict = 2, Idempotent = true, KeepFor = \"12:00:00\", ValidateOnly = true), Require<MayRefill>] public static partial class RefillCart", "[Feature] public static partial class RefillCart")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x/{id}\"), Public] public static partial class Bad { public sealed record Query(CartId Id, long Version); static int Handle(Query query, [Load(IfMatch = \"Version\")] Cart.Open cart) => 1; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{id}\"), Public] public static partial class Bad { public sealed record Command(CartId Id, [Header(\"X-Version\")] long Version); static int Handle(Command command, [Load(IfMatch = \"Version\")] Cart.Open cart) => 1; }")]
    [InlineData("RYK010", "CartId Id, [ETag] int Items", "CartId Id, [ETag] DateTimeOffset Items")]
    [InlineData("RYK010", "CartId Id, [ETag] int Items", "[ETag] CartId Id, [ETag] int Items")]
    [InlineData("RYK010", "public sealed record Response(CartId Id, [ETag] int Items)", "public sealed record Item([ETag] int Number); public sealed record Response(CartId Id, [ETag] int Items)")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Bad { public sealed record Command(int Number); public sealed record Response([ETag] int Number); static Response Handle(Command command) => new(1); }")]
    [InlineData("RYK010", "[Job(\"tidy\", Batch = 100,", "[Timed, Job(\"tidy\", Batch = 100,")]
    [InlineData("RYK010", "[On, Watched] public static partial class Announce", "[On, Timed] public static partial class Announce")]
    [InlineData("RYK010", "[Workflow, OnError(\"conflict\", Reaction.Retry), Watched]", "[Workflow, OnError(\"conflict\", Reaction.Retry), Timed]")]
    [InlineData("RYK010", "Require<MayClose>, Timed]", "Require<MayClose>, Watched]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T>; [Job(\"wrapped\"), Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T> : IBehavior<T, Delivery> where T : IEvent { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); } [Job(\"wrapped\"), Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T> : IBehavior<T, Delivery> where T : IEvent { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); }", "OnError(\"conflict\", Reaction.Retry), Watched]", "OnError(\"conflict\", Reaction.Retry), Wrap]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T> : IBehavior<T, Delivery> where T : struct { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); }", "[Module(\"shop\")]", "[Module(\"shop\"), Wrap]")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public static class Hidden { [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; private sealed class Wrap<T> : IBehavior<T, Delivery> { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); } } [Job(\"wrapped\"), Hidden.Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(string))] public sealed class WrapAttribute : Attribute; [Job(\"wrapped\"), Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Job(\"wrapped\"), Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TO> : IBehavior<TO, TM> { public Task<TM> Handle(TO message, Next<TM> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TO> : IBehavior<TM, TO> where TO : Delivery { public Task<TO> Handle(TM message, Next<TO> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, IJobScheduler jobs, CancellationToken token)")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, IUnitOfWork unit, CancellationToken token)")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, [Load(Key = \"Id\")] Cart.Open cart, CancellationToken token)")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, StartCart.Handler start, CancellationToken token)")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static async Task<IEnumerable<Violation>> Validate(ShopDb.Reads reads, string command, CancellationToken token)", "row.Id == command.From", "true")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static IEnumerable<Violation> Validate(Command command, TimeProvider clock) => []; static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)")]
    [InlineData("RYK010", "static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token) =>\n        await reads.Carts.AnyAsync(row => row.Id == command.From, token) ? [] : [new Violation(\"from\", \"Does not exist.\")];", "static Task Validate(Command command) => Task.CompletedTask;")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed record Loose([Traced] int Number);")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed class Loose { [Traced] public int Number => 1; }")]
    [InlineData("RYK010", "[Event(\"shop.packed\")] public sealed partial record PackedUp(CartId CartId);", "[Event(\"shop.packed\")] public sealed partial record PackedUp(CartId CartId, [Traced] Note Note);")]
    [InlineData("RYK010", "[Event(\"shop.packed\")] public sealed partial record PackedUp(CartId CartId);", "[Event(\"shop.packed\")] public sealed partial record PackedUp(CartId CartId, [property: Traced] IReadOnlyList<int> Numbers);")]
    // What becomes of an event that finds no workflow, or one that is further along.
    [InlineData("RYK010", "[On] public static Decision<Here> Begin", "[On(IfMissing = Otherwise.Ignore)] public static Decision<Here> Begin")]
    [InlineData("RYK010", "[On(After = \"01:00:00\")] public Decision<Bored> Tire", "[On(After = \"01:00:00\", IfLate = Otherwise.Ignore)] public Decision<Bored> Tire")]
    [InlineData("RYK010", "[On] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Ignore)] public Decision<Gone> Leave")]
    [InlineData("RYK010", "[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Fail, IfLate = Otherwise.Fail)] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave", "[On(IfLate = Otherwise.Ignore)] public Decision<Gone> Leave")]
    [InlineData("RYK010", "[On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)] public Decision<Here> Stay", "[On(IfMissing = Otherwise.Ignore)] public Decision<Here> Again(Closed closed) => this; [On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)] public Decision<Here> Stay")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(IfMissing = Otherwise.Ignore)] public static partial class Hear { static void Handle(Closed closed) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true, IfLate = Otherwise.Ignore)] public static partial class Hear { static void Handle(Closed closed) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true)] public static partial class Hear { static Decision<Cart.Open> Handle(Closed closed) => Cart.Start(closed.CartId); }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true)] public static partial class Hear { static IReadOnlyList<Decision<Cart.Open>> Handle(Closed closed) => [Cart.Start(closed.CartId)]; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true)] public static partial class Hear { static void Handle(Closed closed, IJobScheduler jobs) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true)] public static partial class Hear { static void Handle(Closed closed, AddItem.Handler other) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(EveryHost = true)] public static partial class Hear { static void Handle(Closed closed) { } static IEvent? GaveUp(Failure failure) => null; }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Event(\"shop.asked\")] public sealed partial record Asked([Secret] string Token); [On(EveryHost = true)] public static partial class Hear { static void Handle(Asked asked) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Event(\"shop.asked\")] public sealed partial record Asked([Secret, Traced] string Token);")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Event(\"shop.asked\", Key = nameof(Token))] public sealed partial record Asked([Secret] string Token);")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Job(\"ask\", Key = nameof(Args.Token))] public static partial class Ask { public sealed record Args([Secret] string Token); static void Handle(Args args) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/ask\"), Public] public static partial class Ask { public sealed record Command([Secret] string Token); static void Handle(Command command) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; public sealed record Card([Secret] string Number); [Event(\"shop.paid\")] public sealed partial record Paid(Card Card);")]
    [InlineData("RYK010", "[On] public static Decision<Here> Begin", "[On(EveryHost = true)] public static Decision<Here> Begin")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(After = \"01:00:00\")] public static partial class Hear { static void Handle(Closed closed) { } }")]
    [InlineData("RYK010", "public interface IClockFace;", "public interface IClockFace; [On(Key = \"CartId\")] public static partial class Hear { static void Handle(Closed closed) { } }")]
    // An event that comes after the workflow was deleted finds none.
    [InlineData("RYK010", "[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave")]
    [InlineData("RYK010", "[On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)] public Decision<Here> Stay", "[On(IfLate = Otherwise.Ignore)] public Decision<Here> Stay")]
    [InlineData("RYK010", "30.00:00:00", "30")]
    [InlineData("RYK010", "30.00:00:00", "00:00:00")]
    [InlineData("RYK010", "public sealed partial record Gone(CartId Id) : Visit(Id);", "public sealed partial record Gone(CartId Id) : Visit(Id) { public Decision<Here> Return() => new Here(Id); }")]
    [InlineData("RYK010", "public sealed partial record Gone(CartId Id) : Visit(Id);", "public sealed partial record Gone(CartId Id) : Visit(Id) { public Decision<Gone> Wait() => this; }")]
    [InlineData("RYK010", "[On] public static Decision<Here> Begin", "public Decision<Here> Restart() => new Here(Id); [On] public static Decision<Here> Begin")]
    public Task Application(string id, params string[] changes) => Fails(id, Change(changes));

    /// <summary>There are many reasons, so it has to be the right one.</summary>
    [Theory]
    [InlineData("names no aggregate", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"00:10:00\")")]
    [InlineData("an invalid duration", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"10 minutes\", typeof(Shelf))")]
    [InlineData("reads reads.Shelfs", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"00:10:00\", typeof(Visit))")]
    [InlineData("names Name, which is not", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"00:10:00\", typeof(Shelf), typeof(Name))")]
    [InlineData("names Used, which is not", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"00:10:00\", typeof(Shelf), typeof(Shelf.Used))")]
    [InlineData("names String, which is not", "Cached(\"00:10:00\", typeof(Shelf), typeof(Visit))", "Cached(\"00:10:00\", typeof(Shelf), typeof(string))")]
    [InlineData("takes an ICurrentUser", "Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, ICurrentUser user, CancellationToken token) =>")]
    [InlineData("reads Cart, but does not name it", "Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, IAggregateStore<Cart, CartId> carts, CancellationToken token) =>")]
    [InlineData("reads Cart, but does not name it", "Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, [Load] Cart? cart, CancellationToken token) =>", "public sealed partial record Query(Name? Room);", "public sealed partial record Query(Name? Room, CartId Id);")]
    [InlineData("reads reads.Carts", "row.Place.Room == query.Room).Select(", "row.Place.Room == query.Room && reads.Carts.Any(cart => cart.Id == row.Place.Beside)).Select(")]
    [InlineData("reads reads.Carts", "row.Place.Room == query.Room).Select(", "row.Place.Room == query.Room && Beside(reads).Any()).Select(", "public sealed record Response(IReadOnlyList<ShelfId> Ids);", "public sealed record Response(IReadOnlyList<ShelfId> Ids); static IQueryable<CartId> Beside(ShopDb.Reads reads) => reads.Carts.Select(cart => cart.Id);")]
    [InlineData("Query.Size has a [JsonIgnore]", "public sealed partial record Query(Name? Room);", "public sealed partial record Query(Name? Room, [property: System.Text.Json.Serialization.JsonIgnore] int Size = 1);")]
    [InlineData("Response.Size has a [JsonIgnore]", "Response(IReadOnlyList<ShelfId> Ids)", "Response(IReadOnlyList<ShelfId> Ids, [property: System.Text.Json.Serialization.JsonIgnore] int Size = 1)")]
    [InlineData("so its response is written and read again", "Response(IReadOnlyList<ShelfId> Ids)", "Response(IReadOnlyList<ShelfId> Ids, object? Extra = null)")]
    [InlineData("it commits", "[Feature(Verb.Get, \"/shelves\"), Public,", "[Feature(Verb.Post, \"/shelves\"), Public,", "public sealed partial record Query(Name? Room);", "public sealed partial record Command(Name? Room);", "Handle(Query query, ShopDb.Reads reads", "Handle(Command query, ShopDb.Reads reads")]
    [InlineData("only a feature has a response", "public interface IClockFace;", "public interface IClockFace; [Job(\"cached\"), Cached(\"00:10:00\", typeof(Shelf))] public static partial class CachedJob { static void Handle() { } }")]
    [InlineData("answers with a file", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/shelves.csv\"), Public, Cached(\"00:10:00\", typeof(Shelf))] public static partial class ShelfFile { static FileAnswer Handle() => FileAnswer.From(new byte[0], \"text/csv\"); }")]
    [InlineData("takes an IWorkContext", "Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, IWorkContext work, CancellationToken token) =>")]
    [InlineData("calls GetCart", "Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, GetCart.Handler carts, CancellationToken token) =>")]
    [InlineData("policy about what is loaded", "public interface IClockFace;", "public interface IClockFace; public sealed class MayLook : IPolicy<object, Shelf> { public ValueTask<bool> Allows(ICurrentUser user, object message, Shelf shelf, CancellationToken token) => new(true); } [Feature(Verb.Get, \"/shelves/{id}\"), Require<MayLook>, Cached(\"00:10:00\", typeof(Shelf))] public static partial class SeeShelf { public sealed partial record Query(ShelfId Id); static int Handle(Query query, [Load] Shelf shelf) => 1; }")]
    [InlineData("one by one", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Stream = StreamFormat.JsonLines), Public, Cached(\"00:10:00\", typeof(Shelf))] public static partial class Bad { static IAsyncEnumerable<int> Handle() => null!; }")]
    [InlineData("no response to keep", "public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public, Cached(\"00:10:00\", typeof(Shelf))] public static partial class Bad { static void Handle() { } }")]
    public async Task A_response_that_cannot_be_kept(string why, params string[] changes)
    {
        var errors = await Compiler.Errors(Change(changes));
        Assert.Contains(errors, error => error.StartsWith("RYK010", StringComparison.Ordinal) && error.Contains(why, StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.StartsWith("RYK", StringComparison.Ordinal) && !error.StartsWith("RYK010", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[Job(\"tick\", Every = \"01:00:00\")] public static partial class Tick { static void Handle() { } }")]
    [InlineData("[Job(\"tick\", Queue = \"slow\")] public static partial class Tick { static void Handle() { } }")]
    [InlineData("[Event(\"mine.done\")] public sealed partial record Done(int Number); [On] public static partial class Follow { static void Handle(Done done, IJobScheduler jobs) { } }")]
    [InlineData("[Event(\"mine.done\")] public sealed partial record Done(int Number); [On] public static partial class Follow { static void Handle(Done done) { } static Done GaveUp(Done done, Failure failure) => done; }")]
    [InlineData("[Feature(RetryOnConflict = 3)] public static partial class Count { static int Handle() => 1; }")]
    [InlineData("[Feature(Verb.Post, \"/count\", Idempotent = true), Require<SignedIn>] public static partial class Count { static int Handle() => 1; }")]
    public Task Jobs_need_a_database(string code) =>
        Fails("RYK009", $"[Module(\"mine\")] public static partial class MyModule; {code}");

    [Theory]
    [InlineData("int? Limit) : Cart(Id)\n    {", "int? Limit) : Cart(Id)\n    {\n        public int Size => Items.Count;\n        public int? Limit { get; init; } = Limit is < 0 ? null : Limit;\n        public int? Most { get => Limit; init => Limit = value; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Stream = StreamFormat.JsonLines), Public] public static partial class Look { static async Task<Result<IAsyncEnumerable<string?>>> Handle() { await Task.Yield(); return new Error.NotFound(\"x\"); } }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static async Task<Result<FileAnswer>> Handle() { await Task.Yield(); return FileAnswer.From(System.IO.Stream.Null, \"a/b\", \"c\"); } }")]
    [InlineData("Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>", "Handle(Query query, ShopDb.Reads reads, IAggregateStore<Shelf, ShelfId> shelves, CancellationToken token) =>")]
    [InlineData("row.Place.Room == query.Room).Select(", "row.Place.Room == query.Room && reads.VisitHistory.Any()).Select(")]
    [InlineData("[Feature(Verb.Get, \"/shelves\"), Public, Cached", "[Feature, Cached")]
    [InlineData("[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row) { public bool IsHigh => Row > 3; }")]
    [InlineData("[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row); [Event(\"placed\")] public sealed partial record Placed(Berth Place, System.Collections.Immutable.ImmutableArray<Berth> Others);")]
    [InlineData("[Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);", "[Columns] public sealed record Pair<T>(T Row, Name Room);", "Berth place) =>", "Pair<int> place) =>", "ShelfId Id, Berth Place, Berth? Next)", "ShelfId Id, Pair<int> Place, Pair<int>? Next)", "Broken(ShelfId Id, Berth Place)", "Broken(ShelfId Id, Pair<int> Place)")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\", Group = typeof(BackOffice)), Public] public static partial class Open { static int Handle() => 1; } [Feature(Verb.Get, \"/x\", Group = null), Public] public static partial class Alone { static int Handle() => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [FeatureGroup] public static class Plain; [Feature(Verb.Get, \"/x\", Group = typeof(Plain)), Require<SignedIn>] public static partial class Look { static int Handle() => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/carts/count\"), Public] public static partial class CountAll { static int Handle() => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command([property: Cookie(\"a\")] int? A, [property: RawBody] string Text); static Result<Accepted<int>> Handle(Command command) => new Accepted<int>(null, 1); }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{id}\", RetryOnConflict = 3), Public] public static partial class Bad { public sealed record Command(CartId Id, [RawBody] byte[] Body); static int Handle(Command command, [Load] Cart.Open cart) => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Post, \"/x/{id}\"), Public] public static partial class Both { public sealed record Command(CartId Id, CartId From, long Version); static int Handle(Command command, [Load(Key = \"Id\", IfMatch = \"Version\")] Cart.Open cart, [Load(Key = \"From\", IfMatch = \"Version\")] Cart.Open other) => 1; }")]
    [InlineData("long? Version", "long Version", "CartId Id, [ETag] int Items", "CartId Id, [property: ETag] int? Items")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; public sealed record View([ETag] Name? Name); [Feature] public static partial class Look { static View Handle() => new((Name?)null); } [Feature(Verb.Get, \"/look\"), Public] public static partial class LookToo { static Result<View> Handle() => new View((Name?)null); }")]
    [InlineData("cart => cart.Limit > Least", "cart => cart.Rank == Rank.Low || cart.Rank != Rank.High && Rank.High > Rank.Low", "public interface IClockFace;", "public interface IClockFace; public enum Rank { Low, High }", "int? Limit) : Cart(Id)", "int? Limit, Rank Rank) : Cart(Id)", "new Open(id, [], [], null)", "new Open(id, [], [], null, Rank.Low)")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; static class Fine { static Decision<Cart.Open> Add(Cart.Open cart, Item item) { var next = cart.Add(item); next = next.Then(one => one.Add(item)); _ = cart.Add(item); return next; } }")]
    [InlineData("[Feature(Verb.Get, \"/carts/{id}\"), Public]", "[Feature]", "record Query(CartId Id);", "record Query(CartId Id) { public int? Page { get; init; } }")]
    [InlineData("record Query(CartId Id);", "record Query(CartId Id, int Page = 1, DateOnly Day = default, double Most = double.PositiveInfinity, float Least = -1.5e-7f, decimal? Rate = 0.10m, Verb? Verb = Ryoiki.Verb.Post, string Text = \"\\\"\\n\") { public int Skip => Page * 10; }")]
    [InlineData("[Value<int>(Min = 1)]", "[Value<int>(Min = double.NegativeInfinity, Max = 1e300)]")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; public enum Tone { Soft, Loud } [Job(\"a\", Key = nameof(Args.Tone), Unique = true)] public static partial class A { public sealed record Args(Tone Tone); static void Handle(Args args) { } } [Job(\"b\", Key = \"Number\", UniqueFor = \"01:00:00\")] public static partial class B { public sealed record Args(long Number); static void Handle(Args args) { } } [Job(\"c\", Key = \"Name\")] public static partial class C { internal sealed record Args(Name Name); static void Handle(Args args) { } } [Job(\"d\", Key = \"Both\")] public static partial class D { public sealed record Args(CartId Cart, Guid Other) { public string Both => $\"{Cart}/{Other}\"; } static void Handle(Args args) { } } [Job(\"e\", Key = \"class\")] public static partial class E { public sealed record Args(Guid @class); static void Handle(Args args) { } } [Job(\"f\", Cron = \"0 6 * * *\", TimeZone = \"Europe/Berlin\", ExpiresAfter = \"01:00:00\")] public static partial class F { static void Handle() { } } [Job(\"g\", Key = \"Cart\", UniqueFor = \"01:00:00\")] public static partial class G { public sealed record Args(CartId Cart); static Limited Least() => new(5); static IEnumerable<Decision<Cart.Open>> Handle(Args args, [Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts, IJobScheduler jobs) { Cancel(jobs, args.Cart); return []; } }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Job(\"a\", Batch = 2, Key = \"Cart\", Unique = true, ExpiresAfter = \"01:00:00\", Timeout = \"49.00:00:00\")] internal static partial class A { internal sealed record Args(CartId Cart, int Least); static Limited Least(IReadOnlyList<Args> batch) => new(batch[0].Least); static AllOrNothing<Cart.Open> Handle(IReadOnlyList<Args> batch, [Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts, IJobScheduler jobs, CancellationToken token) => carts.Select(cart => cart.Add(cart.Items[0])).AllOrNothing(); static IEvent? GaveUp(Args args, Failure failure) => null; } [Job(\"b\", Batch = 100)] public static partial class B { public sealed record Args(string Text); static async Task<Result> Handle(IReadOnlyList<Args> batch) { await Task.Yield(); return Result.Ok; } } [Event(\"a\", Key = nameof(Name))] public sealed partial record Named(Name Name); [Event(\"b\", Key = \"Both\")] public sealed partial record Mixed(CartId Cart, int Number) { public string Both => $\"{Cart}/{Number}\"; } [Event(\"c\", Key = \"class\")] public sealed partial record Classed(Guid @class);")]
    [InlineData("Every = \"01:00:00\"", "Every = \"1.12:30\"", "After = \"1.00:00:00\"", "After = \"23:59:59.5\"")]
    [InlineData("record Shipped(CartId CartId);", "record Shipped(CartId CartId, Uri Link, Version Version, Half Half, char Letter, KeyValuePair<string, int> Pair, ReadOnlyMemory<byte> Bytes, System.Text.Json.JsonElement Json, Spot Spot, Place Place, Marker Marker, Tuple<int, int> Two, NonEmpty<Spot> Spots) { public string? Extra { get; init; } public string Text { get; } = Link.ToString(); }", "public interface IClockFace;", "public interface IClockFace; public readonly record struct Spot(int X, int Y); public sealed record Marker; public sealed class Place(string city) { public string City { get; } = city; public int Length => City.Length; [System.Text.Json.Serialization.JsonIgnore] public int Cache = 0; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { [System.Text.Json.Serialization.JsonDerivedType(typeof(Circle), \"circle\")] public abstract record Response; public sealed record Circle(int Radius) : Response; static Response Handle() => new Circle(1); }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public sealed record Response(object? Any, IReadOnlyDictionary<CartId, Name> Names, System.Text.Json.Nodes.JsonNode? Node, EntityList<Item> Items, NonEmpty<int>? Numbers, IQueryable<Note> Notes, System.Collections.Immutable.ImmutableStack<int> Stack, Uri Link, System.Numerics.Complex Large, IDictionary<string, object?> More) { public int Size => 1; [System.Text.Json.Serialization.JsonIgnore] public int Cache = 0; public Response? Next { get; } } static Response Handle() => null!; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { static async IAsyncEnumerable<int> Handle() { yield return 1; await Task.Yield(); } }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x\"), Public] public static partial class Look { public class Response { public int Width { get; } } static Response[] Handle() => []; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look { public abstract record Response; public sealed record Circle(int Radius) : Response; static Response Handle() => new Circle(1); }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; public sealed record Extra(string First) { public string? Second { get; init; } } public sealed record Two(string First) { public Two() : this(\"\") { } } [Feature(Verb.Post, \"/x\"), Public] public static partial class Look { public sealed record Command(object? Any, System.Text.Json.JsonElement Json, Extra Extra, Two Two, IEnumerable<Extra>? Extras, HashSet<Name>? Names); static int Handle(Command command) => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature] public static partial class Look { internal sealed record Response(int Number); static Response[] Handle() => []; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; public static class Outer { [Service] private static class Rules { public static int One => 1; } }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; internal static partial class Outer { [Feature] internal static partial class Look { internal sealed record Command(int Number); static int Handle(Command command) => 1; } [Service] internal sealed class Store : IDisposable { public void Dispose() { } } }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Feature(Verb.Get, \"/x/{code:regex(^\\\\d{{3}}$)}\"), Public] public static partial class Three { public sealed record Query(string Code); static int Handle(Query query) => 1; } [Feature(Verb.Get, \"/x/{code:regex(^\\\\d{{4}}$)}\"), Public] public static partial class Four { public sealed record Query(string Code); static int Handle(Query query) => 1; } [Feature(Verb.Get, \"/x/{code:regex(^\\\\D{{4}}$)}\"), Public] public static partial class Letters { public sealed record Query(string Code); static int Handle(Query query) => 1; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Event(\"x.y\")] public sealed partial record Kept(int @class, CartId @object); [Feature(Verb.Post, \"/x/{event}\"), Public] public static partial class Look { public sealed record Command(CartId @event, string @class); static Decision<Cart.Open> Handle(Command @params, [Load] Cart.Open @new) => @new.Add(@new.Items[0]); } [Workflow] public closed partial record Flow(CartId Id) { [On] public static Decision<One> @start(Kept kept) => new One(kept.@object); public sealed partial record One(CartId Id) : Flow(Id) { [On(After = \"01:00:00\")] public Decision<Two2> @continue() => new Two2(Id); } public sealed partial record Two2(CartId Id) : Flow(Id); }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; public interface IAudited; public interface IAsk<T>; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : class, IAudited, IAsk<TR> { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap] public static partial class Look { public sealed record Command(int Number) : IAudited, IAsk<string>; static string Handle(Command command) => \"\"; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<,>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull  { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Behavior(typeof(Bare<,>))] public sealed class BareAttribute : Attribute; public sealed class Bare<TM, TR> : IBehavior<TM, Result<TR>> where TR : notnull where TM : struct { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Wrap, Bare] public static partial class Look { static Result Handle() => Result.Ok; }")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Sort<,>))] public sealed class SortAttribute : Attribute; public sealed class Sort<TM, TR> : IBehavior<TM, Result<TR>> where TR : IComparable<TR> { public Task<Result<TR>> Handle(TM message, Next<Result<TR>> next, CancellationToken token) => next(); } [Feature, Sort] public static partial class Look { static Amount Handle() => null!; }")]
    [InlineData("[Module(\"shop\")]", "[Module(\"shop\"), Timed, Watched]")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(TimedBehavior<,>)), Behavior(typeof(WatchedWork<>))] public sealed class BothAttribute : Attribute;", "Require<MayClose>, Timed]", "Require<MayClose>, Both]", "[On, Watched]", "[On, Both]")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T> : IBehavior<T, Delivery> where T : IEvent { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); }", "[On, Watched]", "[On, Wrap]")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; public sealed class Wrap<T> : IBehavior<T, Delivery> where T : IReadOnlyList<Tidy.Args> { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); }", "[Job(\"tidy\",", "[Wrap, Job(\"tidy\",")]
    [InlineData("public interface IClockFace;", "public interface IClockFace; [Behavior(typeof(Wrap<>))] public sealed class WrapAttribute : Attribute; internal sealed class Wrap<T> : IBehavior<T, Delivery> where T : struct { public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next(); } [Job(\"wrapped\"), Wrap] public static partial class Wrapped { static void Handle() { } }")]
    [InlineData("static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static IEnumerable<Violation> Validate(Command command, TimeProvider clock)", "await reads.Carts.AnyAsync(row => row.Id == command.From, token)", "clock.GetUtcNow() > default(DateTimeOffset)")]
    [InlineData("static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token) =>\n        await reads.Carts.AnyAsync(row => row.Id == command.From, token) ? [] : [new Violation(\"from\", \"Does not exist.\")];", "static async IAsyncEnumerable<Violation> Validate(ShopDb.Reads reads, Command command) { if (!await reads.Carts.AnyAsync(row => row.Id == command.From)) yield return new Violation(\"from\", \"Does not exist.\"); }")]
    [InlineData("static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)", "static bool Validate(CartId id) => id.Value.Version > 0; static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token)")]
    [InlineData("public sealed record Args(CartId Cart, string Text);", "public sealed record Args([Traced] CartId? Cart, [property: Traced] string Text, [Traced] decimal? Price = null, [Traced] DayOfWeek Day = default, [Traced] Name? Name = null, [Traced] DateTimeOffset? At = null);", "Key = nameof(Args.Cart), Unique = true", "Key = nameof(Args.Text), Unique = true")]
    [InlineData("record Here(CartId Id) : Visit(Id)", "record Here(CartId Id, DateTimeOffset? EndedAt) : Visit(Id)", "=> new Here(closed.CartId)", "=> new Here(closed.CartId, default)", "[Workflow(History = true, KeepEnded = \"30.00:00:00\")]", "[Workflow(History = true)]")]
    [InlineData("record Here(CartId Id) : Visit(Id)", "record Here(CartId Id, EntityList<Item> History) : Visit(Id)", "=> new Here(closed.CartId)", "=> new Here(closed.CartId, [])", "[Workflow(History = true, KeepEnded = \"30.00:00:00\")]", "[Workflow(KeepEnded = \"00:00:01\")]")]
    [InlineData("[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Fail, IfLate = Otherwise.Ignore)] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave")]
    [InlineData("[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Ignore)] public Decision<Gone> Leave")]
    [InlineData("[On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave", "[On] public Decision<Gone> Leave", "[On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)] public Decision<Here> Stay", "[On] public Decision<Here> Stay", "[Workflow(History = true, KeepEnded = \"30.00:00:00\")]", "[Workflow(History = false)]")]
    public async Task What_looks_similar_but_is_fine_compiles(params string[] changes) => Assert.Empty(await Compiler.Errors(Change(changes)));

    [Fact]
    public async Task Types_of_other_assemblies_are_checked_as_well()
    {
        var reference = Reference("Other", """
            public readonly struct Point { public readonly int X; public Point(int x) => X = x; }
            public sealed record Place(string City) { public int Length => City.Length; }
            """);
        Assert.StartsWith("RYK008", Assert.Single(await Compiler.Errors(Compiler.Compile("[Event(\"a\")] public sealed partial record Done(Point Point);", "Mine", reference))));
        Assert.Empty(await Compiler.Errors(Compiler.Compile("[Event(\"a\")] public sealed partial record Done(Place Place);", "Mine", reference)));
    }

    [Fact]
    public async Task A_module_cannot_reference_another_module()
    {
        var reference = Reference("Other", "[Module(\"other\")] public static partial class OtherModule;");

        var errors = await Compiler.Errors(Compiler.Compile("[Module(\"mine\")] public static partial class MyModule;", "Mine", reference));
        Assert.StartsWith("RYK007", Assert.Single(errors));

        Assert.Empty(await Compiler.Errors(Compiler.Compile("[assembly: RyoikiHost]", "Host", reference)));
    }

    /// <summary>Compiled on their own, because the shop has a database and everything in one assembly.</summary>
    [Fact]
    public async Task A_cached_feature_needs_a_database_and_aggregates_of_its_own_module()
    {
        const string look = "public static partial class Look { public sealed partial record Query(int Number); static int Handle(Query query) => 1; }";
        const string thing = "[Id] public readonly partial record struct ThingId; [Aggregate] public closed partial record Thing(ThingId Id) { public sealed partial record Here(ThingId Id) : Thing(Id); }";
        var errors = await Compiler.Errors(Compiler.Compile(
            $"[Module(\"mine\")] public static partial class MyModule; {thing} [Feature, Cached(\"00:10:00\", typeof(Thing))] {look}", "Mine"));
        Assert.Contains(errors, error => error.StartsWith("RYK009", StringComparison.Ordinal) && error.Contains("Look", StringComparison.Ordinal));

        errors = await Compiler.Errors(Compiler.Compile(
            $"[Module(\"mine\")] public static partial class MyModule; [Feature, Cached(\"00:10:00\", typeof(Thing))] {look}", "Mine", Reference("Shared", thing)));
        Assert.Contains(errors, error => error.StartsWith("RYK010", StringComparison.Ordinal) && error.Contains("of another module", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_group_can_be_in_an_assembly_that_modules_share()
    {
        var shared = Reference("Shared", """
            [FeatureGroup("/portal"), Require<Clerk>] public static class Portal;
            [FeatureGroup("/hidden"), Require<Secret>] public static class Hidden;
            public sealed class Clerk : IPolicy { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); }
            internal sealed class Secret : IPolicy { public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true); }
            """);
        Assert.Empty(await Errors("Portal"));
        Assert.StartsWith("RYK010", Assert.Single(await Errors("Hidden")));

        Task<IReadOnlyList<string>> Errors(string group) => Compiler.Errors(Compiler.Compile(
            $"[Module(\"mine\")] public static partial class MyModule; [Feature(Verb.Get, \"/x\", Group = typeof({group}))] public static partial class Look {{ static int Handle() => 1; }}", "Mine", shared));
    }

    /// <summary>A host compares the whole route, with what the group puts in front of it.</summary>
    [Fact]
    public async Task Modules_can_have_the_same_route_in_different_groups()
    {
        const string look = "public static partial class Look { static int Handle() => 1; }";
        MetadataReference[] modules =
        [
            Reference("One", $"[Module(\"one\")] public static partial class OneModule; [FeatureGroup(\"/a\")] public static class A; [Feature(Verb.Get, \"/x\", Group = typeof(A)), Public] {look}"),
            Reference("Two", $"[Module(\"two\")] public static partial class TwoModule; [Feature(Verb.Get, \"/x\"), Public] {look}"),
            Reference("Three", $"[Module(\"three\")] public static partial class ThreeModule; [Feature(Verb.Get, \"/a/x\"), Public] {look}"),
        ];
        Assert.Empty(await Compiler.Errors(Compiler.Compile("[assembly: RyoikiHost]", "Host", modules[..2])));
        Assert.StartsWith("RYK009", Assert.Single(await Compiler.Errors(Compiler.Compile("[assembly: RyoikiHost]", "Host", modules))));
    }

    [Theory]
    [InlineData("same", "", "")]
    [InlineData("two", "[Event(\"x.done\")] public sealed partial record Done(int Number);", "[Event(\"x.done\")] public sealed partial record Ended(int Number);")]
    [InlineData("two", "[Feature(Verb.Get, \"/x/{id}\"), Public] static partial class Look { public sealed record Query(int Id); static int Handle(Query query) => 1; }", "[Feature(Verb.Get, \"/X/{number}\"), Public] static partial class See { public sealed record Query(int Number); static int Handle(Query query) => 1; }")]
    public async Task Modules_of_one_host_cannot_share_names(string second, string one, string two)
    {
        MetadataReference[] modules =
        [
            Reference("One", $"[Module(\"same\")] public static partial class OneModule; {one}"),
            Reference("Two", $"[Module(\"{second}\")] public static partial class TwoModule; {two}"),
        ];

        Assert.StartsWith("RYK009", Assert.Single(await Compiler.Errors(Compiler.Compile("[assembly: RyoikiHost]", "Host", modules))));
        Assert.Empty(await Compiler.Errors(Compiler.Compile("[assembly: RyoikiHost]", "Host", modules[0])));
    }

    private static MetadataReference Reference(string name, string source)
    {
        using var stream = new MemoryStream();
        Assert.True(Compiler.Generate(Compiler.Compile(source, name)).Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success);
        stream.Position = 0;
        return MetadataReference.CreateFromStream(stream);
    }

    [Fact]
    public async Task A_module_that_saves_needs_a_database()
    {
        var errors = await Compiler.Errors("""
            [Id] public readonly partial record struct CartId;
            [Aggregate] public closed partial record Cart(CartId Id)
            {
                public static Decision<Open> Start(CartId id) => new Open(id);
                public sealed partial record Open(CartId Id) : Cart(Id);
            }
            [Module("shop")] public static partial class ShopModule;
            [Feature] public static partial class StartCart { static Decision<Cart.Open> Handle() => Cart.Start(CartId.New()); }
            """);
        Assert.StartsWith("RYK009", Assert.Single(errors));
    }

    [Fact]
    public void Every_rule_links_to_its_documentation()
    {
        var documentation = File.ReadAllText(Path.Combine(Compiler.Repository, "docs", "diagnostics.md"));
        foreach (var rule in Compiler.Analyzers.SelectMany(analyzer => analyzer.SupportedDiagnostics))
        {
            Assert.EndsWith($"docs/diagnostics.md#{rule.Id.ToLowerInvariant()}", rule.HelpLinkUri);
            Assert.Contains($"<a id=\"{rule.Id.ToLowerInvariant()}\"></a>", documentation);
        }
    }

    private static string Change(string[] changes)
    {
        var source = Sources.Everything.ReplaceLineEndings("\n");
        foreach (var change in changes.Chunk(2))
        {
            Assert.Contains(change[0], source);
            source = source.Replace(change[0], change[1]);
        }

        return source;
    }

    /// <summary>The expected error must be there. Follow-up compiler errors are fine; other rules firing are not.</summary>
    private static async Task Fails(string id, string source)
    {
        var errors = await Compiler.Errors(source);
        Assert.Contains(errors, error => error.StartsWith(id, StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.StartsWith("RYK", StringComparison.Ordinal) && !error.StartsWith(id, StringComparison.Ordinal));
    }
}
