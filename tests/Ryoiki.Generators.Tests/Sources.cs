namespace Ryoiki.Generators.Tests;

internal static class Sources
{
    /// <summary>One small module that uses every attribute.</summary>
    public const string Everything = """
        namespace Shop;

        [Id] public readonly partial record struct CartId;
        [Id] public readonly partial record struct ItemId;
        [Value<string>(MaxLength = 10, Pattern = "^[a-z]+$")] public sealed partial record Name;
        [Value<int>(Min = 1)] public sealed partial record Amount;
        [Event("shop.closed")] public sealed partial record Closed([Traced] CartId CartId, DateTimeOffset At);
        [Event("shop.shipped", Version = 2)] public sealed partial record Shipped(CartId CartId);
        [Event("shop.packed")] public sealed partial record PackedUp(CartId CartId);
        [Event("shop.signed", Key = nameof(CartId))] public sealed partial record Signed(CartId CartId);
        public sealed record Note(string Text);

        [Entity] public sealed partial record Item(ItemId Id, Name Name, Amount Amount)
        {
            public static Item Create(Name name, Amount amount) => new(ItemId.New(), name, amount);
        }

        [Aggregate]
        public closed partial record Cart(CartId Id)
        {
            public static Decision<Open> Start(CartId id) => new Open(id, [], [], null);

            public sealed partial record Open(CartId Id, EntityList<Item> Items, System.Collections.Immutable.ImmutableArray<Note> Notes, int? Limit) : Cart(Id)
            {
                public Decision<Open> Add(Item item) => this with { Items = Items.With(item) };

                public Decision<Done> Close(DateTimeOffset at) => NonEmpty.From(Items) is { } items
                    ? new Done(Id, items, at).Raise(new Closed(Id, at))
                    : new DomainError("cart.empty", "Nothing to close.");
            }

            public sealed partial record Done(CartId Id, NonEmpty<Item> Items, DateTimeOffset At) : Cart(Id);
        }

        [Id] public readonly partial record struct ShelfId;
        [Columns] public sealed record Berth(Name Room, CartId? Beside, DayOfWeek? Day, int? Row);

        [Aggregate]
        public closed partial record Shelf(ShelfId Id)
        {
            public static Decision<Used> Build(ShelfId id, Berth place) => new Used(id, place, null);

            public sealed partial record Used(ShelfId Id, Berth Place, Berth? Next) : Shelf(Id)
            {
                public Decision<Broken> Break() => new Broken(Id, Place);
            }

            public sealed partial record Broken(ShelfId Id, Berth Place) : Shelf(Id);
        }

        [Feature(Verb.Get, "/shelves"), Public, Cached("00:10:00", typeof(Shelf), typeof(Visit))]
        public static partial class ListShelves
        {
            public sealed partial record Query(Name? Room);
            public sealed record Response(IReadOnlyList<ShelfId> Ids);
            static async Task<Result<Response>> Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>
                new Response([.. await reads.Shelfs.Where(row => query.Room == null || row.Place.Room == query.Room).Select(row => row.Id).ToListAsync(token)]);
        }

        [Specification]
        public sealed partial record InRoom(Name Room)
        {
            Expression<Func<Shelf.Used, bool>> Criteria() => shelf => shelf.Place.Room == Room && shelf.Next != null && shelf.Next.Row > 1;
        }

        [Specification]
        public sealed partial record Holding(CartId Id, Name Name)
        {
            Expression<Func<Cart.Open, bool>> Criteria() => cart => cart.Id == Id && cart.Items.Any(item => item.Name == Name);
        }

        [Specification]
        public sealed partial record Limited(int Least)
        {
            Expression<Func<Cart.Open, bool>> Criteria() => cart => cart.Limit > Least;
        }

        [Module("shop")] public static partial class ShopModule;
        public sealed partial class ShopDb(DbContextOptions<ShopDb> options) : ModuleDbContext(options);

        internal sealed class CartItemsConfiguration : IEntityTypeConfiguration<CartItemsRow>
        {
            public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<CartItemsRow> item) => item.HasIndex(row => row.Name);
        }

        public sealed class MayClose : IPolicy<CloseCart.Command, Cart.Open>
        {
            public ValueTask<bool> Allows(ICurrentUser user, CloseCart.Command message, Cart.Open state, CancellationToken token) => new(true);
        }

        [Behavior(typeof(TimedBehavior<,>))] public sealed class TimedAttribute : Attribute;
        public sealed class TimedBehavior<TMessage, TResponse> : IBehavior<TMessage, Result<TResponse>> where TResponse : notnull
        {
            public Task<Result<TResponse>> Handle(TMessage message, Next<Result<TResponse>> next, CancellationToken token) => next();
        }

        [Behavior(typeof(WatchedWork<>))] public sealed class WatchedAttribute : Attribute;
        public sealed class WatchedWork<TMessage> : IBehavior<TMessage, Delivery>
        {
            public Task<Delivery> Handle(TMessage message, Next<Delivery> next, CancellationToken token) => next();
        }

        [Feature(Verb.Post, "/carts"), Public] public static partial class StartCart
        {
            public sealed record Response(CartId Id);
            static Decision<Cart.Open> Handle() => Cart.Start(CartId.New());
            static Response Respond(Cart.Open cart) => new(cart.Id);
        }

        [Feature(Verb.Post, "/carts/{id}/items"), Public] public static partial class AddItem
        {
            public sealed partial record Command(CartId Id, Name Name, Amount? Amount, IReadOnlyList<Note>? Notes);
            static IEnumerable<Violation> Validate(Command command) =>
                command.Notes is { Count: > 5 } ? [new Violation("notes", "Too many.")] : [];
            static Decision<Cart.Open> Handle(Command command, [Load] Cart.Open cart) =>
                command.Amount is { } amount ? cart.Add(Item.Create(command.Name, amount)) : new DomainError("none", "None.");
        }

        [Feature(Verb.Post, "/carts/{id}/close"), Require<SignedIn>, Require<MayClose>, Timed] public static partial class CloseCart
        {
            public sealed partial record Command(CartId Id, Name Name);
            static Decision<Cart.Done> Handle(Command command, [Load<Holding>] Cart.Open cart, TimeProvider clock) => cart.Close(clock.GetUtcNow());
        }

        [Feature(Verb.Post, "/carts/{id}/absorb", RetryOnConflict = 2), Require<MayAbsorb>] public static partial class AbsorbCart
        {
            public sealed partial record Command([Traced] CartId Id, CartId From);
            static async Task<IEnumerable<Violation>> Validate(Command command, ShopDb.Reads reads, CancellationToken token) =>
                await reads.Carts.AnyAsync(row => row.Id == command.From, token) ? [] : [new Violation("from", "Does not exist.")];
            public sealed record Response(CartId Id, DateTimeOffset At);
            static (Decision<Cart.Open>, Decision<Cart.Done>) Handle(
                Command command, [Load(Key = "Id")] Cart.Open cart, [Load(Key = "From")] Cart.Open other, TimeProvider clock) =>
                (cart.Add(other.Items[0]), other.Close(clock.GetUtcNow()));
            static Response Respond(Cart.Open cart, Cart.Done other) => new(cart.Id, other.At);
        }

        public sealed class MayAbsorb : IPolicy<AbsorbCart.Command, Cart.Open>
        {
            public ValueTask<bool> Allows(ICurrentUser user, AbsorbCart.Command message, Cart.Open state, CancellationToken token) => new(true);
        }

        [Feature(Verb.Get, "/carts/{id}"), Public] public static partial class GetCart
        {
            public sealed partial record Query(CartId Id);
            public sealed record Response(string State);
            static async Task<Result<Response>> Handle(Query query, ShopDb.Reads reads, CancellationToken token) =>
                await reads.Carts.Where(row => row.Id == query.Id).Select(row => new Response(row.State)).SingleOrDefaultAsync(token)
                    is { } found ? found : new Error.NotFound("cart");
        }

        [Feature(Verb.Put, "/carts/{id}/item", RetryOnConflict = 2, Idempotent = true, KeepFor = "12:00:00", ValidateOnly = true), Require<MayRefill>] public static partial class RefillCart
        {
            public sealed partial record Command(CartId Id, Name Name, Amount Amount, long? Version);
            static IEnumerable<Violation> Validate(Command command, IClockFace clock) => [];
            public sealed record Response(CartId Id, [ETag] int Items);
            static Decision<Cart.Open> Handle(Command command, [Load(IfMatch = nameof(Command.Version))] Cart.Open cart) =>
                cart.Add(Item.Create(command.Name, command.Amount));
            static Response Respond(Cart.Open cart) => new(cart.Id, cart.Items.Count);
        }

        public sealed class MayRefill : IPolicy<RefillCart.Command, Cart.Open>
        {
            public ValueTask<bool> Allows(ICurrentUser user, RefillCart.Command message, Cart.Open cart, CancellationToken token) => new(true);
        }

        [Feature(Verb.Post, "/carts/{id}/label"), Public] public static partial class LabelCart
        {
            public sealed partial record Command(
                CartId Id, [Header("X-Tenant")] Name Tenant, [Cookie("tags")] int? Tag, IReadOnlyList<Amount> Amounts,
                Microsoft.AspNetCore.Http.IFormFile File, IReadOnlyList<Microsoft.AspNetCore.Http.IFormFile>? More);
            static Created<string> Handle(Command command) => new($"/carts/{command.Id}", command.File.FileName);
        }

        [Feature(Verb.Post, "/hooks"), Public] public static partial class ReceiveHook
        {
            public sealed partial record Command([Header("X-Codes")] IReadOnlyList<int>? Codes, [RawBody] byte[] Body);
            static Result Handle(Command command) => Result.Ok;
        }

        [Feature(Verb.Patch, "/carts/{id}"), Public] public static partial class PatchCart
        {
            public sealed partial record Command(CartId Id, Change<Name> Name, Change<Name?> Other, Change<int?> Limit);
            static Accepted Handle(Command command) => new($"/carts/{command.Id}");
        }

        [Feature(Verb.Get, "/carts/news", Stream = StreamFormat.ServerSentEvents), Public] public static partial class CartNews
        {
            static IAsyncEnumerable<string> Handle(IClockFace clock) => null!;
        }

        [FeatureGroup("/back/"), Require<SignedIn>] public static class BackOffice;

        [Feature(Verb.Get, "/carts/count", Group = typeof(BackOffice)), Require<InOffice>] public static partial class CountCarts
        {
            static Task<int> Handle(ShopDb.Reads reads, CancellationToken token) => reads.Carts.CountAsync(token);
        }

        public sealed class InOffice : IPolicy
        {
            public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true);
        }

        public interface IClockFace;
        [Service] internal sealed class ClockFace : IClockFace;

        [OnError<TimeoutException>(Reaction.Pause, For = "00:05:00")]
        [OnError("face.odd", Reaction.Skip)]
        [On, Watched] public static partial class Announce
        {
            static Signed GaveUp(Failure failure, Closed closed) => new(closed.CartId);
            static Task<Result> Handle(Closed closed, IClockFace face, IJobScheduler jobs) => Task.FromResult(Result.Ok);
        }

        [OnError<InvalidOperationException>(Reaction.GiveUp)]
        [Job("limits", Every = "01:00:00"), Watched] public static partial class CheckLimits
        {
            static IEvent? GaveUp(Failure failure) => null;
            static Limited Least() => new(5);
            static IEnumerable<Decision<Cart.Open>> Handle([Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts) => [];
        }

        [On(EveryHost = true), OnError<TimeoutException>(Reaction.Skip), Watched] public static partial class ForgetCart
        {
            static void Handle(Closed closed, IClockFace face) { }
        }

        [Job("nudge", Key = nameof(Args.Cart), Unique = true, UniqueFor = "01:00:00", ExpiresAfter = "1.00:00:00"), Watched] public static partial class Nudge
        {
            public sealed record Args(CartId Cart, string Text);
            static void Handle(Args args) { }
        }

        [Job("tidy", Batch = 100, Key = nameof(Args.Cart), Timeout = "00:05:00")] public static partial class Tidy
        {
            public sealed record Args([Traced] CartId Cart);
            static IEvent? GaveUp(Args args, Failure failure) => null;
            static Limited Least(IReadOnlyList<Args> batch) => new(batch.Count);
            static AllOrNothing<Cart.Open> Handle(IReadOnlyList<Args> batch, [Load<Limited>(Max = 10)] IReadOnlyList<Cart.Open> carts) =>
                new[] { carts[0].Add(carts[0].Items[0]) }.AllOrNothing();
        }

        [Workflow, OnError("conflict", Reaction.Retry), Watched]
        public closed partial record Shipping(CartId Id)
        {
            [On] public static Decision<Waiting> Begin(Closed closed) => new Waiting(closed.CartId);

            public sealed partial record Waiting(CartId Id) : Shipping(Id)
            {
                [On] public Decision<Packed> Pack(PackedUp packed) => new Packed(Id, null);
                [On] public Decision<Over> Arrive(Shipped shipped) => new Over(Id);
                [On(After = "1.00:00:00")] public Decision<Over> GiveUp() => new Over(Id);
            }

            public sealed partial record Packed(CartId Id, DateTimeOffset? Until) : Shipping(Id)
            {
                [On(At = nameof(Until))] public Decision<Over> Lose() => new Over(Id);
                [On] public Decision<Over> Sign(Signed signed) => new Over(Id);
            }

            public sealed partial record Over(CartId Id) : Shipping(Id);
        }

        [Workflow(History = true, KeepEnded = "30.00:00:00")]
        public closed partial record Visit(CartId Id)
        {
            [On] public static Decision<Here> Begin(Closed closed) => new Here(closed.CartId);

            public sealed partial record Here(CartId Id) : Visit(Id)
            {
                [On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)] public Decision<Here> Stay(PackedUp packed) => this;
                [On(IfMissing = Otherwise.Fail)] public Decision<Gone> Leave(Signed signed) => new Gone(Id);
                [On(After = "01:00:00")] public Decision<Bored> Tire() => new Bored(Id);
            }

            public sealed partial record Bored(CartId Id) : Visit(Id)
            {
                [On] public Decision<Gone> Leave(Signed signed) => new Gone(Id);
            }

            public sealed partial record Gone(CartId Id) : Visit(Id);
        }
        """;
}
