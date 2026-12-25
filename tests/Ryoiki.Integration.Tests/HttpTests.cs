using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ryoiki.AspNetCore;
using Ryoiki.Testing;
using Shop.Auditing;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Ryoiki.Integration.Tests;

public sealed class HttpTests(Postgres postgres)
{
    private readonly Guid _customer = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_order_goes_from_draft_to_paid()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);

        var order = await client.Open();
        Assert.Equal(HttpStatusCode.NoContent, (await client.AddLine(order, "a-1", quantity: 2, price: 12.5m)).StatusCode);
        var placed = await client.Place(order);
        Assert.Equal(HttpStatusCode.OK, placed.StatusCode);
        Assert.Equal(ShopApp.Start, (await placed.Json()).GetProperty("placedAt").GetDateTimeOffset());

        var read = await (await client.GetAsync($"/orders/{order}", Token)).Json();
        Assert.Equal("Placed", read.GetProperty("state").GetString());
        var line = Assert.Single(read.GetProperty("lines").EnumerateArray());
        Assert.Equal(("A-1", 2, 12.5m), (line.GetProperty("sku").GetString(), line.GetProperty("quantity").GetInt32(), line.GetProperty("price").GetDecimal()));

        await shop.Services.RunDueWork(Token);
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>("SELECT state FROM orders.fulfilments"));
        Assert.Equal(25m, await shop.Scalar<decimal>("SELECT due FROM orders.fulfilments"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'send-receipt' AND done_at IS NOT NULL"));

        Assert.Equal(HttpStatusCode.OK, (await client.Pay(order, 25)).StatusCode);
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Completed", await shop.Scalar<string>("SELECT state FROM orders.fulfilments"));

        // The plugin's behaviors are around the two features that asked for it, and the handler of a module that did.
        Assert.Equal(
            [("AddLines", true), ("PlaceOrder", true), ("catalog.ReserveOrderedProducts", true)],
            shop.Services.GetRequiredService<AuditLog>().Entries.Select(entry => (entry.Feature, entry.Succeeded)));
    }

    [Fact]
    public async Task Every_problem_is_reported_at_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());

        var response = await shop.For(_customer).PostAsJsonAsync("/orders/not-an-id/lines", new
        {
            lines = new object[] { new { sku = "", quantity = 0, price = -1 }, new { sku = "OK", quantity = "two" } },
        }, Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            ["id", "lines[0].price", "lines[0].quantity", "lines[0].sku", "lines[1].price", "lines[1].quantity"],
            (await response.Json()).GetProperty("errors").EnumerateObject().Select(error => error.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("{ not json", "application/json")]
    [InlineData("[]", "application/json")]
    [InlineData("{ \"lines\": [] }", "application/json")]
    [InlineData("{ \"lines\": null }", "application/json")]
    [InlineData("", "application/json")]
    public async Task Malformed_bodies_are_bad_requests(string body, string type)
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var response = await shop.For(_customer).PostAsync(
            $"/orders/{Guid.NewGuid()}/lines", new StringContent(body, Encoding.UTF8, type), Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Who_opens_an_order_learns_where_it_is()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var opened = await client.PostAsJsonAsync("/orders", new { }, Token);
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var order = await (await client.GetAsync(opened.Headers.Location, Token)).Json();
        Assert.Equal((await opened.Json()).GetProperty("id").GetGuid(), order.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Each_kind_of_failure_has_its_status()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (owner, stranger, anonymous) = (shop.For(_customer), shop.For(Guid.NewGuid()), shop.For(null));
        var order = await owner.Open();

        await Fails(anonymous.PostAsJsonAsync("/orders", new { }, Token), HttpStatusCode.Forbidden, "forbidden");
        await Fails(owner.Place(order), HttpStatusCode.UnprocessableEntity, "order.empty");
        await Fails(stranger.AddLine(order, "A"), HttpStatusCode.NotFound, "not_found");
        await Fails(owner.GetAsync($"/orders/{Guid.NewGuid()}", Token), HttpStatusCode.NotFound, "not_found");
        await Fails(owner.Pay(Guid.NewGuid()), HttpStatusCode.NotFound, "not_found");

        (await owner.AddLine(order, "A")).EnsureSuccessStatusCode();
        await Fails(stranger.Place(order), HttpStatusCode.Forbidden, "forbidden");
        await Fails(anonymous.Place(order), HttpStatusCode.Forbidden, "forbidden");
        await Fails(stranger.GetAsync($"/orders/{order}", Token), HttpStatusCode.NotFound, "not_found");
        await Fails(stranger.DeleteAsync($"/orders/{order}/lines/A", Token), HttpStatusCode.Forbidden, "forbidden");
        await Fails(owner.DeleteAsync($"/orders/{order}/lines/B", Token), HttpStatusCode.NotFound, "not_found");
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/orders/{order}/lines/A", Token)).StatusCode);
        (await owner.AddLine(order, "A")).EnsureSuccessStatusCode();
        (await owner.Place(order)).EnsureSuccessStatusCode();
        await Fails(owner.Place(order), HttpStatusCode.Conflict, "conflict");

        static async Task Fails(Task<HttpResponseMessage> request, HttpStatusCode status, string code)
        {
            var response = await request;
            Assert.Equal((status, code), (response.StatusCode, (await response.Json()).GetProperty("code").GetString()));
        }
    }

    [Fact]
    public async Task A_conflict_does_not_tell_which_state_the_aggregate_is_in()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var order = await shop.For(_customer).OpenAndPlace();

        var response = await shop.For(Guid.NewGuid()).Place(order);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain("Placed", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Behaviors_see_a_caller_without_an_identity_being_denied()
    {
        await using var shop = new ShopApp(
            await postgres.CreateDatabase(), services: services => services.Replace(ServiceDescriptor.Scoped<ICurrentUser, Nameless>()));
        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(_customer).AddLine(Guid.NewGuid(), "A")).StatusCode);
        Assert.False(Assert.Single(shop.Services.GetRequiredService<AuditLog>().Entries).Succeeded);
    }

    /// <summary>Signed in, but with a token that does not say who it is.</summary>
    private sealed class Nameless : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public TId Id<TId>() where TId : struct, IId<TId> => throw new AccessDeniedException();

        public bool HasClaim(string type, string value) => false;

        public IReadOnlyList<string> Claims(string type) => [];
    }

    [Fact]
    public async Task A_feature_can_load_one_aggregate_and_create_another_of_its_kind()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var first = await client.OpenAndPlace();

        var response = await client.PostAsync($"/orders/{first}/repeat", null, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var second = (await response.Json()).GetProperty("id").GetGuid();

        Assert.NotEqual(first, second);
        Assert.Equal("Placed", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{first}'"));
        Assert.Equal("Draft", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{second}'"));
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));
    }

    [Fact]
    public async Task A_feature_changes_two_aggregates_or_neither()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var (order, other) = (await client.Open(), await client.Open());
        (await client.AddLine(order, "A")).EnsureSuccessStatusCode();
        (await client.AddLine(other, "B", quantity: 3)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await Merge(client, order, other)).StatusCode);
        var lines = (await (await client.GetAsync($"/orders/{order}", Token)).Json()).GetProperty("lines").EnumerateArray();
        Assert.Equal([("A", 1), ("B", 3)], lines.Select(line => (line.GetProperty("sku").GetString(), line.GetProperty("quantity").GetInt32())));
        Assert.Equal("merged", await shop.Scalar<string>($"SELECT reason FROM orders.orders WHERE id = '{other}'"));
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));

        // The other order is already cancelled when this one refuses its lines, but neither is saved.
        var full = await client.Open();
        var many = Enumerable.Range(0, 49).Select(i => new { sku = $"S-{i}", quantity = 1, price = 1 });
        (await client.PostAsJsonAsync($"/orders/{full}/lines", new { lines = many }, Token)).EnsureSuccessStatusCode();
        var refused = await Merge(client, full, order);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "order.too_many_lines"), (refused.StatusCode, (await refused.Json()).GetProperty("code").GetString()));
        Assert.Equal(49L, await shop.Scalar<long>($"SELECT count(*) FROM orders.order_lines WHERE parent_id = '{full}'"));
        Assert.Equal("Draft", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{order}'"));

        Assert.Equal(HttpStatusCode.BadRequest, (await Merge(client, order, order)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Merge(client, order, other)).StatusCode);
    }

    [Fact]
    public async Task Whoever_changes_two_aggregates_must_be_allowed_to_change_both()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (client, stranger) = (shop.For(_customer), shop.For(Guid.NewGuid()));
        var (mine, theirs) = (await client.Open(), await stranger.Open());

        Assert.Equal(HttpStatusCode.Forbidden, (await Merge(client, mine, theirs)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Merge(client, theirs, mine)).StatusCode);
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Draft' AND version = 1"));
    }

    [Fact]
    public async Task The_same_aggregate_cannot_be_changed_twice_at_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), services: services =>
        {
            var real = services.Single(service => service.ServiceType == typeof(IAggregateStore<Order, OrderId>)).ImplementationType!;
            services.Replace(ServiceDescriptor.Scoped<IAggregateStore<Order, OrderId>>(provider =>
                new OnlyOne<Order, OrderId>((IAggregateStore<Order, OrderId>)ActivatorUtilities.CreateInstance(provider, real))));
        });
        var client = shop.For(_customer);
        var order = await client.Open();
        (await client.AddLine(order, "A")).EnsureSuccessStatusCode();

        // Both start from the same draft, so without the check the later change would win and take its own lines twice.
        var refused = await Merge(client, order, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("The same Order cannot be changed twice at once.", (await refused.Json()).GetProperty("title").GetString());
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Draft' AND version = 2"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));
    }

    private static Task<HttpResponseMessage> Merge(HttpClient client, Guid order, Guid from) =>
        client.PostAsJsonAsync($"/orders/{order}/merge", new { from }, Token);

    [Fact]
    public async Task Queries_read_the_query_string_and_reuse_specifications()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        await client.Open();
        shop.Clock.Advance(TimeSpan.FromDays(10));
        await client.Open();

        Assert.Equal(1, await Count(5));
        Assert.Equal(0, await Count(20));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/orders/stale?days=x", Token)).StatusCode);

        async Task<int> Count(int days) => (await (await client.GetAsync($"/orders/stale?days={days}", Token)).Json()).GetProperty("count").GetInt32();
    }

    [Fact]
    public async Task OpenApi_describes_ids_and_values_as_primitives()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var document = await (await shop.CreateClient().GetAsync("/openapi/v1.json", Token)).Json();
        var paths = document.GetProperty("paths");

        var remove = paths.GetProperty("/orders/{id}/lines/{sku}").GetProperty("delete");
        Assert.Equal("orders.RemoveLine", remove.GetProperty("operationId").GetString());
        Assert.Equal(["id:path:string", "sku:path:string"], remove.GetProperty("parameters").EnumerateArray().Select(parameter =>
            $"{parameter.GetProperty("name")}:{parameter.GetProperty("in")}:{parameter.GetProperty("schema").GetProperty("type")}"));

        var add = paths.GetProperty("/orders/{id}/lines").GetProperty("post");
        Assert.Equal(["lines"], Body(add).GetProperty("properties").EnumerateObject().Select(property => property.Name));
        var lines = Body(add).GetProperty("properties").GetProperty("lines");
        lines = lines.TryGetProperty("$ref", out var reference)
            ? document.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!.Split('/')[^1])
            : lines;
        Assert.Equal(("array", 1), (lines.GetProperty("type").GetString(), lines.GetProperty("minItems").GetInt32()));
        Assert.Equal(["sku", "quantity", "price"], lines.GetProperty("items").GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Equal(["204", "400", "default"], add.GetProperty("responses").EnumerateObject().Select(response => response.Name));
        Assert.False(paths.GetProperty("/orders/{id}/place").GetProperty("post").TryGetProperty("requestBody", out _));
        Assert.Equal(["order", "amount"], Body(paths.GetProperty("/payments").GetProperty("post")).GetProperty("properties").EnumerateObject().Select(property => property.Name));

        Assert.False(Body(paths.GetProperty("/orders").GetProperty("post")).TryGetProperty("required", out var required) && required.GetArrayLength() > 0);

        var schemas = document.GetProperty("components").GetProperty("schemas");
        Assert.Equal(
            (1, 999), (schemas.GetProperty("Quantity").GetProperty("minimum").GetInt32(), schemas.GetProperty("Quantity").GetProperty("maximum").GetInt32()));
        Assert.Equal(0, schemas.GetProperty("Money").GetProperty("minimum").GetInt32());

        // It is changed to upper case before it is checked, so a client must not check what it is about to send.
        Assert.False(schemas.GetProperty("Sku").TryGetProperty("pattern", out _));

        // Every feature has a Command and a Response, but each keeps its own schema.
        Assert.True(schemas.TryGetProperty("OpenOrderResponse", out _));
        Assert.True(schemas.TryGetProperty("GetOrderResponse", out _));
        Assert.True(schemas.TryGetProperty("AddLinesLine", out _));

        // So does each list of its items.
        Assert.True(schemas.TryGetProperty("PageOfListOrdersItem", out var orders));
        Assert.True(schemas.TryGetProperty("PageOfBrowseProductsItem", out var products));
        Assert.NotEqual(orders.GetProperty("properties").GetProperty("items").ToString(), products.GetProperty("properties").GetProperty("items").ToString());
        Assert.Equal("string", schemas.GetProperty("Cursor").GetProperty("type").GetString());
        Assert.Equal(["cursor:query", "city:query", "size:query"], paths.GetProperty("/orders").GetProperty("get").GetProperty("parameters").EnumerateArray()
            .Select(parameter => $"{parameter.GetProperty("name")}:{parameter.GetProperty("in")}"));
        Assert.Equal("uuid", schemas.GetProperty("OrderId").GetProperty("format").GetString());

        static JsonElement Body(JsonElement operation) =>
            operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
    }

    [Fact]
    public async Task Values_inside_types_the_generator_does_not_unpack_are_still_validated()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        FeatureEndpoints.AddServices(builder.Services);
        await using var app = builder.Build();
        FeatureEndpoints.Map<List<Sku>, int>(
            app, "POST", "/skus", "test", "Skus", isPublic: false, [],
            (RequestReader reader, out List<Sku> skus) =>
            {
                skus = reader.Required<List<Sku>>("skus", WireReaders.Json<List<Sku>>);
                return reader.IsValid;
            },
            (_, skus, _) => Task.FromResult<Result<int>>(skus.Count));
        await app.StartAsync(Token);
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/skus", new { skus = new[] { "A", "B" } }, Token)).StatusCode);
        var invalid = await client.PostAsJsonAsync("/skus", new { skus = new[] { "A", "not valid!" } }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("invalid Sku", (await invalid.Json()).GetProperty("errors").GetProperty("skus")[0].GetString());
    }

    [Fact]
    public async Task Only_json_bodies_are_read()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var response = await shop.For(_customer).PostAsync(
            "/orders", new StringContent("{}", Encoding.UTF8, "text/plain"), Token);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }
}

/// <summary>
/// The real store, except that every ID finds the aggregate that was loaded first. The sample refuses to merge an order into
/// itself, so this is how a feature gets to change one order twice.
/// </summary>
file sealed class OnlyOne<TAggregate, TId>(IAggregateStore<TAggregate, TId> store) : IAggregateStore<TAggregate, TId>
    where TAggregate : class, IAggregate<TId>
    where TId : struct, IId<TId>
{
    private TId? _first;

    public Task<TAggregate?> Find(TId id, CancellationToken cancellationToken) => store.Find(_first ??= id, cancellationToken);

    public Task<Result<TState>> Load<TState>(TId id, CancellationToken cancellationToken) where TState : class, TAggregate =>
        store.Load<TState>(_first ??= id, cancellationToken);

    public Task<Result<TState>> Find<TState>(ISpecification<TState> specification, CancellationToken cancellationToken)
        where TState : class, TAggregate => store.Find(specification, cancellationToken);

    public Task<IReadOnlyList<TState>> List<TState>(
        ISpecification<TState> specification, int max, CancellationToken cancellationToken) where TState : class, TAggregate =>
        store.List(specification, max, cancellationToken);

    public Result<TState> Add<TState>(Decision<TState> decision) where TState : class, TAggregate => store.Add(decision);

    public Result<TState> Update<TState>(Decision<TState> decision) where TState : class, TAggregate => store.Update(decision);

    public Result<TState> Save<TState>(Decision<TState> decision) where TState : class, TAggregate => store.Save(decision);

    public Result Guard(TAggregate aggregate) => store.Guard(aggregate);

    public bool IsAt(TAggregate aggregate, long version) => store.IsAt(aggregate, version);

    public Result<Removed<TState>> Remove<TState>(Decision<Removed<TState>> decision) where TState : class, TAggregate => store.Remove(decision);
}
