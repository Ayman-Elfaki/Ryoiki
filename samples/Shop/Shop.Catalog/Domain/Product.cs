using Ryoiki;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;

namespace Shop.Catalog.Domain;

[Id]
public readonly partial record struct ReservationId;

/// <summary>Units set aside for an order. It remembers which one, so that asking twice changes nothing.</summary>
[Entity]
public sealed partial record Reservation(ReservationId Id, OrderId Order, int Units)
{
    public static Reservation Create(ReservationId id, OrderId order, int units) => new(id, order, units);
}

public static class CatalogErrors
{
    public static readonly DomainError OutOfStock = new("product.out_of_stock", "There are not enough units left.");

    public static readonly DomainError Discontinued = new("product.discontinued", "This product is no longer sold.");

    public static readonly DomainError Reserved = new("product.reserved", "Someone has already ordered it. Discontinue it instead.");

    public static readonly DomainError SamePrice = new("product.same_price", "It already has this price.");
}

/// <summary>Only a product that is <see cref="Listed"/> has a stock, so a sold-out one cannot be sold.</summary>
[Aggregate(Stamped = true)]
public closed partial record Product(ProductId Id)
{
    public static Decision<Listed> List(ProductId id, Sku sku, ProductName name, Category category, Money price, Quantity stock) =>
        new Listed(id, sku, name, category, price, stock.Value, [], null);

    /// <param name="Position">Where the staff put it on the page. One without a position comes after those.</param>
    public sealed partial record Listed(
        ProductId Id, Sku Sku, ProductName Name, Category Category, Money Price, int Stock, EntityList<Reservation> Reservations, int? Position)
        : Product(Id)
    {
        public Decision<Listed> MoveTo(int position) => this with { Position = position };

        public Decision<Listed> ChangePrice(Money price) => price == Price
            ? CatalogErrors.SamePrice
            : (this with { Price = price }).Raise(new PriceChanged(Id, Sku, price));

        public Decision<Listed> Edit(ProductName? name, Category? category) =>
            this with { Name = name ?? Name, Category = category ?? Category };

        public Decision<Listed> Restock(Quantity units) => this with { Stock = Stock + units.Value };

        /// <summary>Taking the last unit leads to another state, so the decision is about any product.</summary>
        public Decision<Product> Reserve(OrderId order, int units, DateTimeOffset at)
        {
            if (Reservations.Any(reservation => reservation.Order == order))
            {
                return this;
            }

            if (units > Stock)
            {
                return CatalogErrors.OutOfStock;
            }

            var reservations = Reservations.With(Reservation.Create(ReservationId.New(), order, units));
            return units < Stock
                ? this with { Stock = Stock - units, Reservations = reservations }
                : new SoldOut(Id, Sku, Name, Category, Price, reservations, at, Position);
        }

        public Decision<Listed> Release(OrderId order) =>
            this with { Stock = Stock + Reserved(Reservations, order), Reservations = Without(Reservations, order) };

        public Decision<Discontinued> Discontinue() => new Discontinued(Id, Sku, Name);

        /// <summary>For one that was listed by mistake. Nothing of it is kept, and its SKU is free again.</summary>
        public Decision<Removed<Listed>> Remove() => Reservations.Count > 0 ? CatalogErrors.Reserved : this.AsRemoved();
    }

    public sealed partial record SoldOut(
        ProductId Id, Sku Sku, ProductName Name, Category Category, Money Price, EntityList<Reservation> Reservations, DateTimeOffset SoldOutAt,
        int? Position) : Product(Id)
    {
        public Decision<SoldOut> MoveTo(int position) => this with { Position = position };

        public Decision<Listed> Restock(Quantity units) =>
            new Listed(Id, Sku, Name, Category, Price, units.Value, Reservations, Position);

        public Decision<Product> Release(OrderId order) => Reserved(Reservations, order) is var units and > 0
            ? new Listed(Id, Sku, Name, Category, Price, units, Without(Reservations, order), Position)
            : this;

        public Decision<Discontinued> Discontinue() => new Discontinued(Id, Sku, Name);
    }

    public sealed partial record Discontinued(ProductId Id, Sku Sku, ProductName Name) : Product(Id)
    {
        /// <summary>Its stock is gone, so there is nothing to give back.</summary>
        public Decision<Discontinued> Release() => this;
    }

    private static int Reserved(EntityList<Reservation> reservations, OrderId order) =>
        reservations.Where(reservation => reservation.Order == order).Sum(reservation => reservation.Units);

    private static EntityList<Reservation> Without(EntityList<Reservation> reservations, OrderId order) =>
        [.. reservations.Where(reservation => reservation.Order != order)];
}
