using System.Text.Json;
using Ryoiki.Testing;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;
using Xunit;

namespace Ryoiki.Tests;

public sealed class CoreTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_default_result_is_an_error_not_an_unhandled_null()
    {
        Result<string> result = default;

        var text = result switch
        {
            string value => value,
            Error error => error.Code,
        };

        Assert.Equal("unexpected", text);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Then_keeps_the_events_of_both_transitions_and_stops_at_the_first_error()
    {
        Draft().Then(draft => draft.Add(Line("A"))).Then(draft => draft.Place(Now)).Then(placed => placed.Cancel("changed my mind"))
            .ShouldBeAccepted(out var events);
        Assert.Equal(["orders.order-placed", "orders.order-cancelled"], events.Select(raised => raised.EventName));

        var called = false;
        var rejected = Draft().Then(draft => draft.Place(Now)).Then(placed =>
        {
            called = true;
            return placed.Cancel("never");
        });
        Assert.Equal("order.empty", rejected.ShouldBeRejected<DomainError>().Code);
        Assert.False(called);
    }

    [Fact]
    public void Transitions_never_change_the_original()
    {
        var before = Draft().ShouldBeAccepted();
        var after = before.Add(Line("A")).ShouldBeAccepted();

        Assert.Empty(before.Lines);
        Assert.Single(after.Lines);
    }

    [Fact]
    public void Aggregates_are_equal_by_identity_within_one_state()
    {
        var draft = Draft().Then(order => order.Add(Line("A"))).ShouldBeAccepted();
        var changed = draft.Add(Line("B")).ShouldBeAccepted();
        var placed = draft.Place(Now).ShouldBeAccepted();

        Assert.Equal(draft, changed);
        Assert.False(draft.HasSameContentAs(changed));
        Assert.NotEqual<Order>(draft, placed);
        Assert.True(draft.SameIdentityAs(placed));
    }

    [Theory]
    [InlineData(null, "Must not be blank.")]
    [InlineData("  ", "Must not be blank.")]
    [InlineData("a b", "Is not in the expected format.")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ-0123456789", "Must be at most 32 characters.")]
    public void Values_say_what_is_wrong(string? input, string expected)
    {
        Assert.True(Sku.Parse(input).TryGetValue(out Error? error));
        Assert.Equal(expected, Assert.Single(Assert.IsType<Error.Validation>(error).Violations).Message);
    }

    [Fact]
    public void Values_are_normalized_and_can_have_rules_of_their_own()
    {
        Assert.Equal("AB-1", Value(Sku.Parse(" ab-1 ")).Value);
        Assert.False(Money.Parse(1.234m).Succeeded);
        Assert.False(Money.Parse(-1).Succeeded);
        Assert.True(Value(Money.Parse(2)) > Value(Money.Parse(1)));
    }

    [Fact]
    public void An_empty_id_cannot_be_used()
    {
        Assert.Throws<ArgumentException>(() => OrderId.From(Guid.Empty));
        Assert.Throws<InvalidOperationException>(() => (new OrderId[1])[0].Value);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OrderId>($"\"{Guid.Empty}\""));
    }

    [Fact]
    public void Entity_lists_never_hold_one_identity_twice()
    {
        var line = Line("A");
        var replacement = OrderLine.Create(line.Id, Value(Sku.Parse("B")), line.Quantity, line.Price);

        EntityList<OrderLine> lines = [line, Line("C"), replacement];

        Assert.Equal(["B", "C"], lines.Select(item => item.Sku.Value));
        Assert.Single(lines.Without(line.Id));
        Assert.Null(lines.Find(OrderLineId.New()));
        Assert.Null(NonEmpty.From(EntityList<OrderLine>.Empty));
    }

    [Fact]
    public void Specifications_compose_and_do_not_leak_state_between_copies()
    {
        var draft = Draft().Then(order => order.Add(Line("A"))).ShouldBeAccepted();
        var stale = new StaleDraft(Now.AddDays(1));
        var containing = new DraftContaining(draft.Id, Value(Sku.Parse("A")));

        Assert.True((stale & containing).IsSatisfiedBy(draft));
        Assert.False((stale & !containing).IsSatisfiedBy(draft));
        Assert.True((!stale | containing).IsSatisfiedBy(draft));

        // The compiled rule must belong to the instance: a copy with other values is another rule.
        Assert.True(stale.IsSatisfiedBy(draft));
        Assert.False((stale with { Before = Now.AddDays(-1) }).IsSatisfiedBy(draft));
    }

    [Fact]
    public void Events_survive_json()
    {
        var placed = new OrderPlaced(OrderId.New(), CustomerId.New(), Value(Money.Parse(12.5m)), Now);
        var json = JsonSerializer.Serialize(placed);

        Assert.Equal(placed, JsonSerializer.Deserialize<OrderPlaced>(json));
        Assert.DoesNotContain("EventName", json);
    }

    private static Decision<Order.Draft> Draft() => Order.Open(OrderId.New(), CustomerId.New(), null, Now);

    private static OrderLine Line(string sku) =>
        OrderLine.Create(OrderLineId.New(), Value(Sku.Parse(sku)), Value(Quantity.Parse(1)), Value(Money.Parse(1)));

    private static T Value<T>(Result<T> result) where T : class =>
        result.TryGetValue(out T? value) ? value : throw new InvalidOperationException(result.ToString());
}
