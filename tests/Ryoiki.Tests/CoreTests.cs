using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;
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
        var product = new OrderedProduct(Value(Sku.Parse("A-1")), Value(Quantity.Parse(2)));
        var placed = new OrderPlaced(OrderId.New(), CustomerId.New(), Value(Money.Parse(12.5m)), NonEmpty.From([product])!, Now);
        var json = JsonSerializer.Serialize(placed);

        Assert.Equal(placed, JsonSerializer.Deserialize<OrderPlaced>(json));
        Assert.DoesNotContain("EventName", json);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"OrderId":"0198c0de-0000-7000-8000-000000000001","Customer":"0198c0de-0000-7000-8000-000000000002","Total":1,"At":"2027-01-01T00:00:00Z"}""")]
    [InlineData("""{"OrderId":"0198c0de-0000-7000-8000-000000000001","Customer":"0198c0de-0000-7000-8000-000000000002","Total":null,"Products":[{"Sku":"A","Quantity":1}],"At":"2027-01-01T00:00:00Z"}""")]
    public void An_event_that_lacks_something_is_not_handled_with_nulls(string payload) =>
        Assert.Throws<JsonException>(() => new EventEnvelope(Guid.NewGuid(), "orders.placed", 1, payload, Now).Read<OrderPlaced>());

    [Fact]
    public async Task An_event_for_a_later_state_waits_and_one_for_an_earlier_state_does_not()
    {
        Assert.Contains("yet", Assert.IsType<Delivery.Retry>(await Deliver(isEarly: true)).Reason);
        Assert.IsType<Delivery.Dead>(await Deliver(isEarly: false));

        static Task<Delivery> Deliver(bool isEarly) => WorkflowRuntime.Deliver<Order, OrderId>(
            new One<Order, OrderId>(Draft().ShouldBeAccepted()), OrderId.New(), "test", null, _ => null, _ => isEarly, TestContext.Current.CancellationToken);
    }

    private sealed class One<TAggregate, TId>(TAggregate found) : IWorkflowStore<TAggregate, TId>
        where TAggregate : class, IAggregate<TId>
        where TId : struct, IId<TId>
    {
        public Task<TAggregate?> Find(TId id, CancellationToken cancellationToken) => Task.FromResult<TAggregate?>(found);

        public Task<Result<TState>> Load<TState>(TId id, CancellationToken cancellationToken) where TState : class, TAggregate => throw new NotSupportedException();

        public Task<Result<TState>> Find<TState>(ISpecification<TState> specification, CancellationToken cancellationToken) where TState : class, TAggregate => throw new NotSupportedException();

        public Task<IReadOnlyList<TState>> List<TState>(ISpecification<TState> specification, int max, CancellationToken cancellationToken) where TState : class, TAggregate => throw new NotSupportedException();

        public Result<TState> Add<TState>(Decision<TState> decision) where TState : class, TAggregate => throw new NotSupportedException();

        public Result<TState> Update<TState>(Decision<TState> decision) where TState : class, TAggregate => throw new NotSupportedException();

        public Result<TState> Save<TState>(Decision<TState> decision) where TState : class, TAggregate => throw new NotSupportedException();

        public Result Guard(TAggregate aggregate) => throw new NotSupportedException();

        public bool IsAt(TAggregate aggregate, long version) => throw new NotSupportedException();

        public Result<Removed<TState>> Remove<TState>(Decision<Removed<TState>> decision) where TState : class, TAggregate => throw new NotSupportedException();

        public Task<TState?> FindUnmoved<TState>(TId id, long stateVersion, CancellationToken cancellationToken) where TState : class, TAggregate => throw new NotSupportedException();
    }

    [Fact]
    public void Worker_options_that_cannot_work_are_rejected()
    {
        Action<WorkerOptions>[] wrong =
        [
            options => options.PollInterval = TimeSpan.Zero,
            options => options.LeaseDuration = TimeSpan.FromSeconds(-1),
            options => options.LeaseDuration = TimeSpan.FromDays(50),
            options => options.BatchSize = 0,
            options => options.MaxAttempts = 0,
            options => options.KeepDone = TimeSpan.Zero,
            options => options.Queue("slow", queue => queue.Parallelism = 0),
            options => options.Queue("slow", queue => queue.LeaseDuration = TimeSpan.Zero),
            options => options.Queue("slow", queue => queue.MaxAttempts = 0),
            options => options.Jitter = -0.1,
            options => options.Jitter = 11,
            options => options.Breaker = new(0, 1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
            options => options.Breaker = new(1.1, 1, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
            options => options.Breaker = new(0.5, 0, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
            options => options.Breaker = new(0.5, 1, TimeSpan.Zero, TimeSpan.FromMinutes(1)),
            options => options.Queue("slow", queue => queue.Breaker = new(0.5, 1, TimeSpan.FromMinutes(1), TimeSpan.Zero)),
            options => options.Queue("slow", queue => queue.Limit = new(0, TimeSpan.FromMinutes(1))),
            options => options.Queue("slow", queue => queue.Limit = new(1, TimeSpan.Zero)),
            options => options.Events(events => events.Parallelism = 0),
        ];

        Assert.All(wrong, configure => Assert.Throws<ArgumentOutOfRangeException>(
            () => new RyoikiBuilder(new ServiceCollection()).ConfigureWorkers(configure)));
        new RyoikiBuilder(new ServiceCollection()).ConfigureWorkers(options => options.KeepDone = TimeSpan.FromDays(3));
    }

    [Fact]
    public void Work_is_tried_again_for_the_better_part_of_an_hour()
    {
        var options = new WorkerOptions();
        var waits = Enumerable.Range(1, options.MaxAttempts - 1).Select(options.RetryDelay);
        var shortest = waits.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait);
        Assert.InRange(shortest, TimeSpan.FromMinutes(40), TimeSpan.FromHours(1));
        Assert.InRange(shortest * (1 + options.Jitter), TimeSpan.FromMinutes(40), TimeSpan.FromHours(1));
    }

    [Fact]
    public void An_event_that_holds_a_null_is_neither_read_nor_written()
    {
        const string Json = """{"OrderId":"0198c0de-0000-7000-8000-000000000001","Customer":"0198c0de-0000-7000-8000-000000000002","Total":1,"Products":[null],"At":"2027-01-01T00:00:00Z"}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OrderPlaced>(Json, StoredJson.Options));

        var broken = new OrderPlaced(OrderId.New(), CustomerId.New(), Value(Money.Parse(1)), NonEmpty.From([(OrderedProduct)null!])!, Now);
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(broken, StoredJson.Options));
    }

    [Fact]
    public void Collections_survive_json()
    {
        var addresses = NonEmpty.Of(new Address("Main St 1", "Berlin"), new Address("High St 2", "London"));
        Assert.Equal(addresses, JsonSerializer.Deserialize<NonEmpty<Address>>(JsonSerializer.Serialize(addresses)));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NonEmpty<Address>>("[]"));

        EntityList<OrderLine> lines = [Line("A"), Line("B")];
        lines.ShouldHaveSameContentAs(JsonSerializer.Deserialize<EntityList<OrderLine>>(JsonSerializer.Serialize(lines))!);
    }

    [Fact]
    public void Ids_and_values_can_be_dictionary_keys_in_json()
    {
        var byId = ImmutableDictionary<OrderId, int>.Empty.Add(OrderId.New(), 1);
        var bySku = ImmutableDictionary<Sku, int>.Empty.Add(Value(Sku.Parse("A-1")), 2);
        var byQuantity = ImmutableDictionary<Quantity, int>.Empty.Add(Value(Quantity.Parse(3)), 3);

        Assert.Equal(byId, JsonSerializer.Deserialize<ImmutableDictionary<OrderId, int>>(JsonSerializer.Serialize(byId))!);
        Assert.Equal(bySku, JsonSerializer.Deserialize<ImmutableDictionary<Sku, int>>(JsonSerializer.Serialize(bySku))!);
        Assert.Equal(byQuantity, JsonSerializer.Deserialize<ImmutableDictionary<Quantity, int>>(JsonSerializer.Serialize(byQuantity))!);
    }

    /// <summary>A job is found again by its key, so it must not depend on where that was written.</summary>
    [Fact]
    public void The_key_of_a_job_is_the_same_everywhere()
    {
        var id = OrderId.New();
        Assert.Equal(id.Value.ToString("D"), JobKey.Of(id));
        Assert.Equal("A-1", JobKey.Of(Value(Sku.Parse("a-1"))));
        Assert.Equal("Monday", JobKey.Of(DayOfWeek.Monday));

        var negative = new System.Globalization.CultureInfo("") { NumberFormat = { NegativeSign = "~" } };
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = negative;
        try
        {
            Assert.Equal("-5", JobKey.Of(-5L));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }

        // Its column holds 200 characters, and PostgreSQL no null character.
        var texts = new[] { new string('a', 200), new string('a', 201), new string('a', 202), "\0" };
        Assert.Equal(4, texts.Select(JobKey.Of).Distinct().Count());
        Assert.All(texts.Select(JobKey.Of), key => Assert.True(key.Length <= 200 && !key.Contains('\0')));
    }

    /// <summary>Several events share an order, but an order and a customer with the same ID have nothing to do with each other.</summary>
    [Fact]
    public void The_key_of_an_event_tells_what_kind_of_thing_it_is_about()
    {
        var id = OrderId.New();
        var customer = CustomerId.New();
        IEvent cancelled = new OrderCancelled(id, "why"), overdue = new PaymentOverdue(id);
        Assert.Equal($"OrderId:{id.Value:D}", cancelled.EventKey);
        Assert.Equal(cancelled.EventKey, overdue.EventKey);
        Assert.NotEqual(JobKey.Typed(nameof(OrderId), id), JobKey.Typed(nameof(CustomerId), id));
        Assert.True(JobKey.Typed(new string('a', 300), customer).Length <= 200);
    }

    private static Decision<Order.Draft> Draft() => Order.Open(OrderId.New(), CustomerId.New(), null, Now);

    private static OrderLine Line(string sku) =>
        OrderLine.Create(OrderLineId.New(), Value(Sku.Parse(sku)), Value(Quantity.Parse(1)), Value(Money.Parse(1)));

    /// <summary>The tests run without any culture, so what would differ on another server can only be seen in the expression.</summary>
    [Fact]
    public void Specifications_compare_the_beginning_and_end_of_text_as_sql_does()
    {
        var part = "a";
        var compared = Specification.Ordinal<Tuple<string>>(one =>
            one.Item1.StartsWith(part) || !one.Item1.EndsWith("b") || one.Item1.StartsWith('c') || one.Item1.Contains("d"));

        Assert.Equal(2, compared.ToString().Split(", Ordinal)").Length - 1);
        Assert.All([("abc", true), ("xb", false), ("cb", true), ("xdb", true), ("x", true)], text =>
            Assert.Equal(text.Item2, compared.Compile()(Tuple.Create(text.Item1))));
    }

    /// <summary>A rule is interpreted at first and compiled once that has taken a while. An array makes C# choose spans, which cannot be interpreted.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_specification_says_the_same_however_often_it_is_asked(bool isArray)
    {
        var draft = Draft().Then(order => order.Add(Line("A"))).ShouldBeAccepted();
        string[] skus = ["A", "B"];
        IReadOnlyList<string> list = skus;
        var rule = isArray
            ? new Written(order => order.Lines.Any(line => skus.Contains(line.Sku.Value)))
            : new Written(order => order.Lines.Any(line => list.Contains(line.Sku.Value)));
        var empty = Draft().ShouldBeAccepted();
        for (var i = 0; i < 5000; i++)
        {
            Assert.True(Specification.Evaluate(rule, draft));
            Assert.False(Specification.Evaluate(rule, empty));
        }
    }

    private sealed class Written(Expression<Func<Order.Draft, bool>> expression) : ISpecification<Order.Draft>
    {
        public Expression<Func<Order.Draft, bool>> ToExpression() => expression;

        public bool IsSatisfiedBy(Order.Draft candidate) => Specification.Evaluate(this, candidate);
    }

    private static T Value<T>(Result<T> result) where T : class =>
        result.TryGetValue(out T? value) ? value : throw new InvalidOperationException(result.ToString());
}
