using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.Testing;
using Shop.Catalog.Contracts;
using Shop.Catalog.Domain;
using Shop.Catalog.Features;
using Shop.Host;
using Shop.Host.Demo;
using Shop.Orders;
using Shop.Orders.Contracts;

namespace Ryoiki.Integration.Tests;

/// <summary>The catalog of the sample, and how the modules work together.</summary>
public sealed class CatalogTests(Postgres postgres)
{
    private const string Fulfilment = "SELECT state FROM orders.fulfilments WHERE id = ";

    private readonly Guid _customer = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Taking_the_last_unit_sells_a_product_out_and_giving_it_back_lists_it_again()
    {
        var (first, second) = (OrderId.New(), OrderId.New());
        var listed = Product.List(
            ProductId.New(), Value(Sku.Parse("A")), Value(ProductName.Parse("Beans")), Category.Coffee, Value(Money.Parse(10)), Value(Quantity.Parse(3)))
            .ShouldBeAccepted();

        var two = Assert.IsType<Product.Listed>(listed.Reserve(first, 1, ShopApp.Start).ShouldBeAccepted());
        two.Reserve(first, 1, ShopApp.Start).ShouldBeAccepted().ShouldHaveSameContentAs(two);
        Assert.Equal(CatalogErrors.OutOfStock, two.Reserve(second, 3, ShopApp.Start).ShouldBeRejected<DomainError>());

        var soldOut = Assert.IsType<Product.SoldOut>(two.Reserve(second, 2, ShopApp.Start).ShouldBeAccepted());
        var again = Assert.IsType<Product.Listed>(soldOut.Release(second).ShouldBeAccepted());
        Assert.Equal((2, first), (again.Stock, Assert.Single(again.Reservations).Order));
    }

    [Fact]
    public async Task Only_staff_change_the_catalog_and_only_managers_order_large_amounts()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (customer, staff, manager) = (shop.For(_customer), shop.For(Guid.NewGuid(), "staff"), shop.For(Guid.NewGuid(), "staff,manager"));

        Assert.Equal(HttpStatusCode.Forbidden, (await List(customer, "A-1")).StatusCode);
        var id = await Listed(staff, "A-1");
        Assert.Equal(HttpStatusCode.NoContent, (await Restock(staff, id, 100)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Restock(staff, id, 101)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Restock(manager, id, 101)).StatusCode);

        // A role alone is not enough: both policies have to agree.
        Assert.Equal(HttpStatusCode.Forbidden, (await Restock(shop.For(Guid.NewGuid(), "manager"), id, 101)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync("/audit", Token)).StatusCode);
        var audit = await (await staff.GetAsync("/audit", Token)).Json();
        Assert.Equal(6, audit.GetArrayLength());
    }

    /// <summary>The job runs later, in another module and without a request, but it is still known who caused it.</summary>
    [Fact]
    public async Task The_audit_log_knows_whose_order_reserved_the_stock()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (customer, staff) = (shop.For(_customer), shop.For(Guid.NewGuid(), "staff"));
        await Listed(staff, "A-1");
        await customer.OpenAndPlace();
        await shop.Services.RunDueWork(Token);

        var audit = await (await staff.GetAsync("/audit", Token)).Json();
        var entry = Assert.Single(audit.EnumerateArray(), entry => entry.GetProperty("feature").GetString() == "catalog.reserve-stock");
        Assert.True(entry.GetProperty("succeeded").GetBoolean());
        Assert.Equal(_customer, entry.GetProperty("by").GetGuid());
    }

    [Fact]
    public async Task Two_products_cannot_have_the_same_sku()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        await Listed(staff, "A-1");
        var again = await List(staff, "a-1");
        Assert.Equal((HttpStatusCode.Conflict, "product.sku_taken"), (again.StatusCode, (await again.Json()).GetProperty("code").GetString()));
    }

    [Fact]
    public async Task A_price_is_not_changed_by_someone_who_saw_an_older_product()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        var id = await Listed(staff, "A-1");
        var seen = (await (await staff.GetAsync("/products", Token)).Json()).GetProperty("items")[0].GetProperty("version").GetInt64();

        Assert.Equal(HttpStatusCode.NoContent, (await Change(12, seen)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Change(9, seen)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Change(11, null)).StatusCode);
        Assert.Equal(11m, await shop.Scalar<decimal>("SELECT price FROM catalog.products"));

        // Whoever may not change it does not learn which version is right.
        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(_customer).PutAsJsonAsync($"/products/{id}/price", new { price = 1, version = seen }, Token)).StatusCode);

        Task<HttpResponseMessage> Change(decimal price, long? version) =>
            staff.PutAsJsonAsync($"/products/{id}/price", new { price, version }, Token);
    }

    /// <summary>The store is kept in memory, but nobody has to wait for what they have just changed themselves.</summary>
    [Fact]
    public async Task The_store_shows_a_new_price_at_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.EveryHost = true);
        var staff = shop.For(_customer, "staff");
        var id = await Listed(staff, "A-1");

        // Nothing notices a change in SQL, which shows that the list does come from memory. The host also hears of its own commit a
        // moment later, and that empties the cache once more, so the first tries may still find the change.
        var isKept = false;
        for (var price = 100; price < 200 && !isKept; price++)
        {
            var before = await Price();
            await shop.Execute($"UPDATE catalog.products SET price = {price}");
            isKept = await Price() == before;
        }

        Assert.True(isKept);

        (await staff.PutAsJsonAsync($"/products/{id}/price", new { price = 12 }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(12m, await Price());

        async Task<decimal> Price() => (await (await shop.For(null).GetAsync("/products", Token)).Json()).GetProperty("items")[0].GetProperty("price").GetDecimal();
    }

    [Fact]
    public async Task Products_are_arranged_together_or_not_at_all()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        var (a, b, c) = (await Listed(staff, "A-1"), await Listed(staff, "B-1"), await Listed(staff, "C-1"));

        Assert.Equal(HttpStatusCode.NoContent, (await Arrange(c, a)).StatusCode);
        Assert.Equal(["C-1", "A-1", "B-1"], await Skus());

        Assert.Equal(HttpStatusCode.NotFound, (await Arrange(b, a, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Arrange(b, b)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Arrange()).StatusCode);
        (await staff.DeleteAsync($"/products/{c}", Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Arrange(b, a, c)).StatusCode);
        Assert.Equal(["A-1", "B-1"], await Skus());

        Task<HttpResponseMessage> Arrange(params Guid[] ids) => staff.PutAsJsonAsync("/products/order", new { ids }, Token);

        async Task<string?[]> Skus() =>
            [.. (await (await staff.GetAsync("/products", Token)).Json()).GetProperty("items").EnumerateArray().Select(product => product.GetProperty("sku").GetString())];
    }

    [Fact]
    public async Task A_product_listed_by_mistake_can_be_removed_until_someone_orders_it()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostAsync($"/products/{await Listed(staff, "A-1")}/remove", null, Token)).StatusCode);
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM catalog.products"));

        // Its SKU is free again, which a discontinued product still holds.
        var again = await Listed(staff, "A-1");
        await shop.For(_customer).OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        var refused = await staff.PostAsync($"/products/{again}/remove", null, Token);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "product.reserved"), (refused.StatusCode, (await refused.Json()).GetProperty("code").GetString()));
    }

    [Fact]
    public async Task An_order_that_the_client_names_is_opened_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var order = OrderId.New();
        Assert.Equal(HttpStatusCode.NoContent, (await Save(_customer, "Main St 1")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Save(_customer, "Side St 2")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Save(Guid.NewGuid(), "Elsewhere 3")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Save(null, "Nowhere 4")).StatusCode);
        Assert.Equal("Side St 2", await shop.Scalar<string>("SELECT string_agg(ship_to_street, ',') FROM orders.orders"));
        Assert.Equal("Berlin", Assert.Single(await To("Berlin")).GetProperty("city").GetString());
        Assert.Empty(await To("London"));

        async Task<IEnumerable<JsonElement>> To(string city) =>
            (await (await shop.For(_customer).GetAsync($"/orders?city={city}", Token)).Json()).GetProperty("items").EnumerateArray();

        Task<HttpResponseMessage> Save(Guid? customer, string street) =>
            shop.For(customer).PutAsJsonAsync($"/orders/{order}", new { shipTo = new { street, city = "Berlin" } }, Token);
    }

    [Fact]
    public async Task Anyone_can_browse_and_combine_filters()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Database.Prepare(shop.Services, Token);
        var anyone = shop.For(null);

        Assert.Equal(8, (await Skus("")).Length);
        Assert.Equal(["TEA-ASSAM", "TEA-SENCHA"], await Skus("?category=tea"));
        Assert.Equal(["BEAN-COL", "BEAN-DECAF", "TEA-ASSAM", "TEA-SENCHA"], await Skus("?category=coffee&category=tea&maxPrice=13.20"));
        Assert.Equal(["BEAN-COL", "TEA-ASSAM", "TEA-SENCHA"], await Skus("?category=coffee&category=tea&maxPrice=13.20&hideLow=true"));
        Assert.Equal(["KETTLE-CU"], await Skus("?search=%20cOPPer"));
        Assert.Equal(["TEA-SENCHA"], await Skus("?search=tea-s&category=tea"));
        Assert.Empty(await Skus("?search=%25"));
        Assert.Equal(HttpStatusCode.BadRequest, (await anyone.GetAsync("/products?category=cars&maxPrice=1.234", Token)).StatusCode);

        var csv = await anyone.GetStringAsync("/products.csv", Token);
        Assert.Equal("BEAN-COL,\"Huila beans, 250 g\",Listed,12.90,25", csv.Split('\n')[1]);

        async Task<string?[]> Skus(string query) =>
            [.. (await (await anyone.GetAsync($"/products{query}", Token)).Json()).GetProperty("items").EnumerateArray().Select(product => product.GetProperty("sku").GetString())];
    }

    [Fact]
    public async Task Products_come_in_pages_that_an_index_can_find()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Database.Prepare(shop.Services, Token);
        var anyone = shop.For(null);
        List<string?> skus = [];
        string? cursor = null;
        do
        {
            shop.Sql.Clear();
            var page = await (await anyone.GetAsync($"/products?size=3{(cursor is null ? "" : $"&cursor={cursor}")}", Token)).Json();
            skus.AddRange(page.GetProperty("items").EnumerateArray().Select(product => product.GetProperty("sku").GetString()));
            Assert.Equal(8, page.GetProperty("total").GetInt32());
            cursor = page.GetProperty("next").GetString();
        }
        while (cursor is not null);

        Assert.Equal(8, skus.Distinct().Count());
        Assert.Equal(skus.Order(StringComparer.Ordinal), skus);

        var other = await anyone.GetAsync("/products?size=3&cursor=abc", Token);
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.True((await other.Json()).GetProperty("errors").TryGetProperty("cursor", out _));

        var client = shop.For(_customer);
        await client.Open();
        await client.Open();
        cursor = (await (await client.GetAsync("/orders?size=1", Token)).Json()).GetProperty("next").GetString();
        shop.Sql.Clear();
        Assert.Single((await (await client.GetAsync($"/orders?size=1&cursor={cursor}", Token)).Json()).GetProperty("items").EnumerateArray());
        Assert.Contains("o.id < @", Assert.Single(shop.Sql.Commands));

        // One from another list is refused as well, not only one that is none.
        Assert.Equal(HttpStatusCode.BadRequest, (await anyone.GetAsync($"/products?cursor={cursor}", Token)).StatusCode);
    }

    [Fact]
    public async Task A_stamped_row_says_when_it_was_made_and_changed()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        var id = await Listed(staff, "A-1");
        var made = shop.Clock.GetUtcNow();
        Assert.Equal((made, made), await Stamps());

        shop.Clock.Advance(TimeSpan.FromHours(1));
        (await staff.PutAsJsonAsync($"/products/{id}/price", new { price = 12.5m }, Token)).EnsureSuccessStatusCode();
        Assert.Equal((made, made.AddHours(1)), await Stamps());

        // Something that was refused has not changed it.
        shop.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await staff.PutAsJsonAsync($"/products/{id}/price", new { price = 12.5m }, Token)).StatusCode);
        Assert.Equal((made, made.AddHours(1)), await Stamps());

        // A reservation is a child, but it changes its product.
        await shop.For(_customer).OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        Assert.Equal((made, made.AddHours(2)), await Stamps());

        async Task<(DateTimeOffset, DateTimeOffset)> Stamps() => (
            await shop.Scalar<DateTime>("SELECT created_at FROM catalog.products"), await shop.Scalar<DateTime>("SELECT updated_at FROM catalog.products"));
    }

    [Fact]
    public async Task Importing_the_products_again_changes_nothing()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Database.Prepare(shop.Services, Token);
        await Database.Prepare(shop.Services, Token);
        Assert.Equal(8L, await shop.Scalar<long>("SELECT count(*) FROM catalog.products WHERE version = 1"));
    }

    [Fact]
    public async Task A_product_is_edited_in_part_but_not_in_nothing()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        var id = await Listed(staff, "A-1");

        Assert.Equal(HttpStatusCode.NoContent, (await staff.PatchAsJsonAsync($"/products/{id}", new { category = "Tea" }, Token)).StatusCode);
        Assert.Equal("Tea:Beans", await shop.Scalar<string>("SELECT category || ':' || name FROM catalog.products"));

        var nothing = await staff.PatchAsJsonAsync($"/products/{id}", new { }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, nothing.StatusCode);
        Assert.Equal(2, (await nothing.Json()).GetProperty("errors").EnumerateObject().Count());
    }

    [Fact]
    public async Task An_order_reserves_its_products_once_and_gives_them_back_when_nobody_pays()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Listed(shop.For(Guid.NewGuid(), "staff"), "OTHER");
        await Listed(shop.For(_customer, "staff"), "A-1", stock: 8);
        var client = shop.For(_customer);
        var order = await client.Open();
        (await Add(client, order, "A-1", 2)).EnsureSuccessStatusCode();
        (await Add(client, order, "A-1", 1)).EnsureSuccessStatusCode();
        (await client.Place(order)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        Assert.Equal(5, await Stock(shop));

        // Events and jobs run at least once, so all of them do it again.
        await shop.Execute("UPDATE orders.outbox SET done_at = NULL; UPDATE catalog.jobs SET done_at = NULL WHERE name = 'reserve-stock'");
        await shop.Services.RunDueWork(Token);
        Assert.Equal(5, await Stock(shop));

        shop.Clock.Advance(TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Cancelled", await shop.Scalar<string>("SELECT state FROM orders.orders"));
        Assert.Equal(8, await Stock(shop));
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM catalog.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task An_order_that_is_gone_no_longer_reserves_anything()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Listed(shop.For(_customer, "staff"), "A-1", stock: 10);
        var client = shop.For(_customer);
        var (first, second) = (await client.Open(), await client.Open());
        (await Add(client, first, "A-1", 10)).EnsureSuccessStatusCode();
        (await Add(client, second, "A-1", 10)).EnsureSuccessStatusCode();

        // The first takes everything, and the second keeps trying until it is replaced.
        (await client.Place(first)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        (await client.Place(second)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM catalog.jobs WHERE name = 'reserve-stock' AND done_at IS NULL"));
        (await client.PostAsync($"/orders/{second}/change", null, Token)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);

        shop.Clock.Advance(TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);
        await shop.Services.RunDueWork(Token);
        Assert.Equal(25, await Stock(shop));
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM catalog.jobs WHERE name = 'reserve-stock' AND done_at IS NULL"));
    }

    [Fact]
    public async Task An_order_for_something_that_is_no_longer_sold_is_reported_at_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(_customer, "staff");
        var id = await Listed(staff, "A-1", stock: 10);
        var client = shop.For(_customer);
        var order = await client.Open();
        (await Add(client, order, "A-1", 1)).EnsureSuccessStatusCode();
        (await client.Place(order)).EnsureSuccessStatusCode();
        (await staff.DeleteAsync($"/products/{id}", Token)).EnsureSuccessStatusCode();

        var work = await shop.Services.Track(() => Task.CompletedTask, allowFailures: true, Token);
        Assert.Empty(work.Attempts);
        Assert.Equal(1, await shop.Scalar<int>("SELECT attempts FROM catalog.jobs WHERE name = 'reserve-stock' AND dead_at IS NOT NULL"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM catalog.outbox WHERE name = 'catalog.reservation-failed' AND done_at IS NOT NULL"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.inbox WHERE handler = 'orders.ReportFailedReservation'"));
    }

    [Fact]
    public async Task The_price_comes_from_the_catalog_and_open_drafts_follow_it()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var staff = shop.For(Guid.NewGuid(), "staff");
        var id = await Listed(staff, "A-1", price: 10, stock: 8);
        var client = shop.For(_customer);
        var (draft, placed) = (await client.Open(), await client.Open());
        (await Add(client, draft, "A-1", 1)).EnsureSuccessStatusCode();
        (await Add(client, placed, "A-1", 1)).EnsureSuccessStatusCode();
        (await client.Place(placed)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NotFound, (await Add(client, draft, "B-1", 1)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Add(client, draft, "A-1", 9)).StatusCode);

        (await staff.PutAsJsonAsync($"/products/{id}/price", new { price = 12.5m }, Token)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        Assert.Equal(12.5m, await Price(draft));
        Assert.Equal(10m, await Price(placed));

        var same = await staff.PutAsJsonAsync($"/products/{id}/price", new { price = 12.5m }, Token);
        Assert.Equal("product.same_price", (await same.Json()).GetProperty("code").GetString());

        Task<decimal> Price(Guid order) => shop.Scalar<decimal>($"SELECT price FROM orders.order_lines WHERE parent_id = '{order}'");
    }

    [Fact]
    public async Task What_runs_low_is_ordered_every_minute()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Listed(shop.For(_customer, "staff"), "A-1", stock: 2);
        var client = shop.For(_customer);
        var order = await client.Open();
        (await Add(client, order, "A-1", 2)).EnsureSuccessStatusCode();
        (await client.Place(order)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        Assert.Equal("SoldOut", await shop.Scalar<string>("SELECT state FROM catalog.products"));

        shop.Clock.Advance(TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Listed", await shop.Scalar<string>("SELECT state FROM catalog.products"));
        Assert.Equal(25, await Stock(shop));

        shop.Clock.Advance(TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(25, await Stock(shop));
    }

    [Theory]
    [InlineData("never", "Superseded")]
    [InlineData("before", "RefundDue")]
    [InlineData("late", "RefundDue")]
    public async Task Changing_a_placed_order_replaces_it_with_a_draft(string paid, string fulfilment)
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        if (paid == "before")
        {
            (await client.Pay(order)).EnsureSuccessStatusCode();
            await shop.Services.RunDueWork(Token);
            Assert.Equal("Completed", await shop.Scalar<string>($"{Fulfilment}'{order}'"));
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(Guid.NewGuid()).PostAsync($"/orders/{order}/change", null, Token)).StatusCode);
        var response = await (await client.PostAsync($"/orders/{order}/change", null, Token)).Json();
        Assert.Equal(order, response.GetProperty("replaced").GetGuid());
        await shop.Services.RunDueWork(Token);
        if (paid == "late")
        {
            Assert.Equal("Superseded", await shop.Scalar<string>($"{Fulfilment}'{order}'"));
            (await client.Pay(order)).EnsureSuccessStatusCode();
            await shop.Services.RunDueWork(Token);
        }

        Assert.Equal(fulfilment, await shop.Scalar<string>($"{Fulfilment}'{order}'"));
        var orders = (await (await client.GetAsync("/orders", Token)).Json()).GetProperty("items");
        Assert.Equal(
            [("Draft", 1, 10m, null, null), ("Cancelled", 0, 0m, "replaced", fulfilment)],
            orders.EnumerateArray().Select(item => (
                item.GetProperty("state").GetString(), item.GetProperty("lines").GetInt32(), item.GetProperty("total").GetDecimal(),
                item.GetProperty("reason").GetString(), item.GetProperty("fulfilment").GetString())));
        Assert.Equal(response.GetProperty("id").GetGuid(), orders[0].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task An_event_from_before_the_upgrade_still_reaches_everyone_who_handled_it()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var order = OrderId.New();
        await shop.In(services => DemoEndpoints.SaveOldEvent(services.GetRequiredService<OrdersDb>(), order, ShopApp.Start, Token));

        await shop.Services.RunDueWork(Token);
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>($"{Fulfilment}'{order}'"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'send-receipt' AND done_at IS NOT NULL"));
    }

    [Fact]
    public async Task Payments_are_shown_to_the_owner_of_the_order_only()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        (await client.Pay(order)).EnsureSuccessStatusCode();

        Assert.Equal(1, (await (await client.GetAsync($"/payments?order={order}", Token)).Json()).GetProperty("payments").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(Guid.NewGuid()).GetAsync($"/payments?order={order}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(null).GetAsync($"/payments?order={order}", Token)).StatusCode);
    }

    [Fact]
    public async Task Dead_work_can_be_corrected_and_tried_again()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 1);
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        (await client.Pay(order, 1)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);

        // Paid less than it cost, so the amount is corrected.
        const string path = "/ops/billing/events/dead";
        var staff = shop.For(Guid.NewGuid(), "staff");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        var dead = Assert.Single((await (await staff.GetAsync(path, Token)).Json()).GetProperty("items").EnumerateArray());
        Assert.Equal("payment.too_low", dead.GetProperty("kind").GetString());
        var retry = $"{path}/{dead.GetProperty("id").GetGuid()}/retry";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(retry, null, Token)).StatusCode);
        var payload = JsonSerializer.Deserialize<Dictionary<string, object>>(dead.GetProperty("payload").GetString()!)!;
        payload["Amount"] = 10;
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostAsJsonAsync(retry, new { payload }, Token)).StatusCode);
        Assert.Equal(1, (await Queue("billing", "outbox")).GetProperty("waiting").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await staff.PostAsync(retry, null, Token)).StatusCode);
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Completed", await shop.Scalar<string>($"{Fulfilment}'{order}'"));

        async Task<JsonElement> Queue(string module, string name) => (await (await client.GetAsync("/demo/queues", Token)).Json())
            .EnumerateArray().Single(queue => queue.GetProperty("module").GetString() == module && queue.GetProperty("name").GetString() == name);
    }

    [Fact]
    public async Task The_reminder_of_a_draft_moves_with_it_until_the_order_is_placed()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        await Listed(shop.For(Guid.NewGuid(), "staff"), "A-1", stock: 1);
        var order = await client.Open();
        Assert.Equal((1.0, ""), await Reminder());

        shop.Clock.Advance(TimeSpan.FromHours(6));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Add(client, order, "A-1", 2)).StatusCode);
        Assert.Equal((1.0, ""), await Reminder());
        (await Add(client, order, "A-1", 1)).EnsureSuccessStatusCode();
        Assert.Equal((1.25, ""), await Reminder());

        (await client.Place(order)).EnsureSuccessStatusCode();
        Assert.Equal((1.25, "cancelled"), await Reminder());

        async Task<(double Days, string Skipped)> Reminder()
        {
            var due = await shop.Scalar<DateTime>("SELECT due_at FROM orders.jobs WHERE name = 'remind-of-draft'");
            return ((due - ShopApp.Start).TotalDays, await shop.Scalar<string>("SELECT coalesce(failure_kind, '') FROM orders.jobs WHERE name = 'remind-of-draft'"));
        }
    }

    private static Task<HttpResponseMessage> List(HttpClient client, string sku, decimal price = 10, int stock = 10) =>
        client.PostAsJsonAsync("/products", new { sku, name = "Beans", category = "Coffee", price, stock }, Token);

    private static async Task<Guid> Listed(HttpClient client, string sku, decimal price = 10, int stock = 10) =>
        (await (await List(client, sku, price, stock)).EnsureSuccessStatusCode().Json()).GetProperty("id").GetGuid();

    private static Task<HttpResponseMessage> Restock(HttpClient client, Guid product, int units) =>
        client.PostAsJsonAsync($"/products/{product}/restock", new { units }, Token);

    private static Task<HttpResponseMessage> Add(HttpClient client, Guid order, string sku, int quantity) =>
        client.PostAsJsonAsync($"/orders/{order}/products", new { sku, quantity }, Token);

    private static Task<int> Stock(ShopApp shop) => shop.Scalar<int>("SELECT stock FROM catalog.products WHERE sku = 'A-1'");

    private static T Value<T>(Result<T> result) where T : notnull => result switch
    {
        T value => value,
        Error error => throw new InvalidOperationException(error.ToString()),
    };
}
