using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;
using Shop.Orders;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Ryoiki.Integration.Tests;

using Store = IAggregateStore<Order, OrderId>;

public sealed class PersistenceTests(Postgres postgres)
{
    [Fact]
    public async Task Aggregates_survive_a_round_trip_in_every_state()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var draft = Draft("A", "B").ShouldBeAccepted();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", draft.Id))));

        Order expected = await Read(shop, draft.Id);
        Assert.Equal(["A", "B"], Assert.IsType<Order.Draft>(expected).Lines.Select(line => line.Sku.Value));
        Assert.Equal(new Address("Main St 1", "Berlin"), ((Order.Draft)expected).ShipTo);

        await Transition<Order.Draft, Order.Placed>(shop, draft.Id, order => order.Place(ShopApp.Start));
        ((Order.Draft)expected).Place(ShopApp.Start).ShouldBeAccepted().ShouldHaveSameContentAs(Assert.IsType<Order.Placed>(await Read(shop, draft.Id)));

        // Columns the new state does not have are cleared.
        Assert.True(await shop.Scalar<bool>("SELECT opened_at IS NULL AND placed_at IS NOT NULL AND state = 'Placed' FROM orders.orders"));

        await Transition<Order.Placed, Order.Cancelled>(shop, draft.Id, order => order.Cancel("no longer needed"));
        Assert.Equal("no longer needed", Assert.IsType<Order.Cancelled>(await Read(shop, draft.Id)).Reason);
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));
    }

    /// <summary>What docs/concepts.md asks of a migration that gives a record columns of its own.</summary>
    [Fact]
    public async Task The_migration_to_columns_keeps_the_data()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (sent, none) = (OrderId.New(), OrderId.New());
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", sent))));
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Order.Open(none, CustomerId.New(), null, ShopApp.Start))));

        await Migrate("20261224221546_WorkSecrets");
        Assert.Equal("Main St 1, Berlin", await shop.Scalar<string>("SELECT string_agg(ship_to::json ->> 'Street' || ', ' || (ship_to::json ->> 'City'), '|') FROM orders.orders"));
        await Migrate(null);
        Assert.Equal(new Address("Main St 1", "Berlin"), Assert.IsType<Order.Draft>(await Read(shop, sent)).ShipTo);
        Assert.Null(Assert.IsType<Order.Draft>(await Read(shop, none)).ShipTo);

        async Task Migrate(string? target)
        {
            await using var scope = shop.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OrdersDb>().GetService<IMigrator>().MigrateAsync(target, cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Only_what_changed_is_written()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        shop.Sql.Clear();

        await Transition<Order.Draft, Order.Draft>(shop, id, order => order.Add(Line("C")));

        var writes = string.Join("\n", shop.Sql.Commands.Where(sql => !sql.Contains("SELECT", StringComparison.Ordinal)));
        Assert.Contains("UPDATE orders.orders SET version = ", writes);
        Assert.Contains("INSERT INTO orders.order_lines", writes);
        Assert.DoesNotContain("customer", writes);
        Assert.DoesNotContain("ship_to", writes);
        Assert.DoesNotContain("UPDATE orders.order_lines", writes);
        Assert.DoesNotContain("DELETE", writes);

        shop.Sql.Clear();
        await Transition<Order.Draft, Order.Draft>(shop, id, order => order.Add(
            OrderLine.Create(order.Lines[0].Id, order.Lines[0].Sku, Value(Quantity.Parse(7)), order.Lines[0].Price)));
        writes = Assert.Single(shop.Sql.Commands, sql => sql.Contains("UPDATE orders.order_lines", StringComparison.Ordinal));
        Assert.Contains("SET quantity = ", writes);
        Assert.DoesNotContain("sku", writes);
        Assert.DoesNotContain("price", writes);
        Assert.Equal(7, await shop.Scalar<int>("SELECT quantity FROM orders.order_lines WHERE sku = 'A'"));

        shop.Sql.Clear();
        await Transition<Order.Draft, Order.Draft>(shop, id, order => order.Remove(Value(Sku.Parse("C"))));
        writes = string.Join("\n", shop.Sql.Commands);
        Assert.Contains("DELETE FROM orders.order_lines", writes);
        Assert.DoesNotContain("INSERT", writes);
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));
    }

    [Fact]
    public async Task Concurrent_changes_to_children_conflict()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));

        await using var first = shop.Services.CreateAsyncScope();
        await using var second = shop.Services.CreateAsyncScope();
        var results = new List<Result>();
        foreach (var scope in new[] { first, second })
        {
            var store = scope.ServiceProvider.GetRequiredService<Store>();
            var order = Assert.IsType<Order.Draft>(await store.Find(id, TestContext.Current.CancellationToken));
            Assert.True(store.Update(order.Add(Line("C"))).Succeeded);
        }

        foreach (var scope in new[] { first, second })
        {
            results.Add(await UnitOfWork(scope.ServiceProvider).Commit(TestContext.Current.CancellationToken));
        }

        Assert.True(results[0].Succeeded);
        Assert.True(results[1].TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.Equal(3L, await shop.Scalar<long>("SELECT count(*) FROM orders.order_lines"));
    }

    [Fact]
    public async Task Decisions_that_rest_on_each_others_aggregates_cannot_both_commit()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (one, two) = (OrderId.New(), OrderId.New());
        await Save(shop, (store, _) => Task.FromResult<object>((store.Add(Draft("A", "B", one)), store.Add(Draft("A", "B", two)))));

        // Both load both. Each changes another one, so without a guard neither would notice the other.
        await using var first = shop.Services.CreateAsyncScope();
        await using var second = shop.Services.CreateAsyncScope();
        foreach (var (scope, changed) in new[] { (first, one), (second, two) })
        {
            var store = scope.ServiceProvider.GetRequiredService<Store>();
            Order[] loaded = [await Find(store, one), await Find(store, two)];
            Assert.True(store.Update(((Order.Draft)loaded.Single(order => order.Id == changed)).Expire()).Succeeded);
            Assert.All(loaded, order => Assert.True(store.Guard(order).Succeeded));
        }

        Assert.True((await UnitOfWork(first.ServiceProvider).Commit(TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await UnitOfWork(second.ServiceProvider).Commit(TestContext.Current.CancellationToken)).TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.IsType<Order.Cancelled>(await Read(shop, one));
        Assert.IsType<Order.Draft>(await Read(shop, two));
        Assert.Equal(2L, await shop.Scalar<long>($"SELECT version FROM orders.orders WHERE id = '{one}'"));
    }

    [Fact]
    public async Task Nothing_is_saved_when_a_guarded_aggregate_changed()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        await shop.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var original = await Find(store, id);
            await Transition<Order.Draft, Order.Cancelled>(shop, id, order => order.Expire());

            store.Add(Draft("A", "B"));
            Assert.True(store.Guard(original).Succeeded);
            Assert.False((await UnitOfWork(services).Commit(TestContext.Current.CancellationToken)).Succeeded);
        });

        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders"));
    }

    [Fact]
    public async Task Guards_do_not_conflict_with_each_other()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        await using var first = shop.Services.CreateAsyncScope();
        await using var second = shop.Services.CreateAsyncScope();
        foreach (var scope in new[] { first, second })
        {
            var store = scope.ServiceProvider.GetRequiredService<Store>();
            Assert.True(store.Guard(await Find(store, id)).Succeeded);
        }

        shop.Sql.Clear();
        foreach (var scope in new[] { first, second })
        {
            Assert.True((await UnitOfWork(scope.ServiceProvider).Commit(TestContext.Current.CancellationToken)).Succeeded);
        }

        Assert.Equal(2, shop.Sql.Commands.Count(sql => sql.Contains("UPDATE orders.orders SET version = ", StringComparison.Ordinal)));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT version FROM orders.orders"));
    }

    [Fact]
    public async Task A_deadlock_is_a_conflict()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        OrderId[] ids = [.. new[] { OrderId.New(), OrderId.New() }.OrderBy(id => id.Value)];
        await Save(shop, (store, _) => Task.FromResult<object>((store.Add(Draft("A", "B", ids[0])), store.Add(Draft("A", "B", ids[1])))));

        await using var other = new NpgsqlConnection(shop.Connection);
        await other.OpenAsync(TestContext.Current.CancellationToken);
        await Run("SET deadlock_timeout = '30s'; BEGIN; " + Touch(ids[1]));
        await shop.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            store.Guard(await Find(store, ids[0]));
            store.Guard(await Find(store, ids[1]));
            var commit = UnitOfWork(services).Commit(TestContext.Current.CancellationToken);
            while (await shop.Scalar<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0)
            {
                Assert.False(commit.IsCompleted, "The commit should wait for the other transaction.");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            // Now each waits for the other. This one is more patient, so PostgreSQL ends the commit.
            await Run(Touch(ids[0]) + "; ROLLBACK");
            Assert.True((await commit).TryGetValue(out Error? error));
            Assert.IsType<Error.Conflict>(error);
        });

        static string Touch(OrderId id) => $"UPDATE orders.orders SET version = version WHERE id = '{id}'";

        async Task Run(string sql)
        {
            await using var command = new NpgsqlCommand(sql, other);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task After_a_conflict_the_same_scope_loads_everything_again()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        await shop.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var stale = Assert.IsType<Order.Draft>(await store.Find(id, TestContext.Current.CancellationToken));
            await shop.Execute("UPDATE orders.orders SET version = version + 1; UPDATE orders.order_lines SET quantity = 9 WHERE sku = 'A'");
            store.Update(stale.Add(Line("C")));
            Assert.False((await UnitOfWork(services).Commit(TestContext.Current.CancellationToken)).Succeeded);

            var fresh = Assert.IsType<Order.Draft>(await store.Find(id, TestContext.Current.CancellationToken));
            Assert.Equal([9, 1], fresh.Lines.Select(line => line.Quantity.Value));
        });
    }

    [Fact]
    public async Task Saving_an_aggregate_that_was_not_loaded_is_a_bug()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await shop.In(services => Task.FromResult(Assert.Throws<InvalidOperationException>(
            () => services.GetRequiredService<Store>().Update(Draft("A", "B")))));
    }

    [Fact]
    public async Task Rules_that_became_stricter_do_not_lock_out_old_rows()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        await shop.Execute("UPDATE orders.order_lines SET sku = 'old style!' WHERE sku = 'A'");

        Assert.Equal("old style!", Assert.IsType<Order.Draft>(await Read(shop, id)).Lines[0].Sku.Value);
    }

    [Fact]
    public void Json_columns_restore_collections()
    {
        var column = new JsonColumnConverter<NonEmpty<Address>>();
        var addresses = NonEmpty.Of(new Address("Main St 1", "Berlin"));
        Assert.Equal(addresses, column.ConvertFromProvider(column.ConvertToProvider(addresses)));
    }

    [Fact]
    public async Task Corrupt_rows_are_reported_clearly()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var id = OrderId.New();
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        await shop.Execute("UPDATE orders.orders SET opened_at = NULL");
        Assert.Contains("OpenedAt", (await Assert.ThrowsAsync<CorruptStateException>(() => Read(shop, id))).Message);
    }

    [Fact]
    public async Task One_conflict_does_not_hold_back_the_rest_of_a_batch()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        OrderId[] ids = [OrderId.New(), OrderId.New(), OrderId.New()];
        foreach (var id in ids)
        {
            await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B", id))));
        }

        await shop.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var drafts = await store.List(new StaleDraft(ShopApp.Start.AddDays(1)), 10, TestContext.Current.CancellationToken);
            await Transition<Order.Draft, Order.Draft>(shop, ids[1], order => order.Add(Line("C")));

            await FeatureRuntime.CommitEach(
                store, UnitOfWork(services), drafts.Select(draft => draft.Expire()), drafts,
                services.GetRequiredService<ILoggerFactory>(), TestContext.Current.CancellationToken);
        });

        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Cancelled'"));
        Assert.IsType<Order.Draft>(await Read(shop, ids[1]));
    }

    [Fact]
    public async Task Specifications_mean_the_same_in_sql_and_in_memory()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        List<Order.Draft> drafts = [];
        foreach (var skus in new[] { ("A", "B"), ("B", "C"), ("C", "D") })
        {
            var decision = Order.Open(OrderId.New(), CustomerId.New(), null, ShopApp.Start.AddDays(drafts.Count))
                .Then(order => order.Add(Line(skus.Item1))).Then(order => order.Add(Line(skus.Item2)));
            drafts.Add(decision.ShouldBeAccepted());
            await Save(shop, (store, _) => Task.FromResult<object>(store.Add(decision)));
        }

        // A placed order must never match a rule about drafts.
        await Save(shop, (store, _) => Task.FromResult<object>(store.Add(Draft("A", "B").Then(order => order.Place(ShopApp.Start)))));

        var stale = new StaleDraft(ShopApp.Start.AddDays(1.5));
        var owned = new DraftOwnedBy(drafts[0].Id, drafts[0].Customer);
        var containing = new DraftContaining(drafts[1].Id, Value(Sku.Parse("C")));
        (ISpecification<Order.Draft> Rule, int Matches)[] rules =
        [
            (stale, 2), (owned, 1), (containing, 1), (!stale, 1), (!owned, 2), (stale & owned, 1), (stale & !owned, 1),
            (owned | containing, 2), (!(owned | containing), 1), (stale & (owned | !containing), 1),
            (new LargeStale(2, ShopApp.Start.AddDays(1.5)), 2), (new LargeStale(3, ShopApp.Start.AddDays(9)), 0),
            (new OnlySmallQuantities(Value(Quantity.Parse(1))), 3), (new OnlySmallQuantities(Value(Quantity.Parse(999))) & !stale, 1),
            (new DraftOwnedBy(drafts[0].Id, drafts[1].Customer), 0), (new DraftContaining(drafts[0].Id, Value(Sku.Parse("Z"))), 0),
        ];

        foreach (var (rule, matches) in rules)
        {
            shop.Sql.Clear();
            var found = await shop.In(services => services.GetRequiredService<Store>().List(rule, 10, TestContext.Current.CancellationToken));
            Assert.Equal(drafts.Where(rule.IsSatisfiedBy).Select(order => order.Id.Value).Order(), found.Select(order => order.Id.Value).Order());
            Assert.Equal(matches, found.Count);
            Assert.Contains("WHERE", shop.Sql.Commands[0]);
        }
    }

    private static Task Save(ShopApp shop, Func<Store, CancellationToken, Task<object>> stage) => shop.In(async services =>
    {
        await stage(services.GetRequiredService<Store>(), TestContext.Current.CancellationToken);
        Assert.True((await UnitOfWork(services).Commit(TestContext.Current.CancellationToken)).Succeeded);
    });

    private static Task Transition<TFrom, TTo>(ShopApp shop, OrderId id, Func<TFrom, Decision<TTo>> transition)
        where TFrom : Order where TTo : Order =>
        Save(shop, async (store, token) => store.Update(transition(Assert.IsType<TFrom>(await store.Find(id, token)))));

    private static Task<Order> Read(ShopApp shop, OrderId id) =>
        shop.In(async services => (await services.GetRequiredService<Store>().Find(id, TestContext.Current.CancellationToken))!);

    private static async Task<Order> Find(Store store, OrderId id) => (await store.Find(id, TestContext.Current.CancellationToken))!;

    private static IUnitOfWork UnitOfWork(IServiceProvider services) => services.GetRequiredKeyedService<IUnitOfWork>("orders");

    private static Decision<Order.Draft> Draft(string first, string second, OrderId? id = null) =>
        Order.Open(id ?? OrderId.New(), CustomerId.New(), new Address("Main St 1", "Berlin"), ShopApp.Start)
            .Then(order => order.Add(Line(first))).Then(order => order.Add(Line(second)));

    private static OrderLine Line(string sku) =>
        OrderLine.Create(OrderLineId.New(), Value(Sku.Parse(sku)), Value(Quantity.Parse(1)), Value(Money.Parse(1)));

    private static T Value<T>(Result<T> result) where T : class =>
        result.TryGetValue(out T? value) ? value : throw new InvalidOperationException(result.ToString());
}

[Specification]
public sealed partial record LargeStale(int Lines, DateTimeOffset Before)
{
    private Expression<Func<Order.Draft, bool>> Criteria() =>
        order => order.Lines.Count >= Lines && new StaleDraft(Before).IsSatisfiedBy(order);
}

[Specification]
public sealed partial record OnlySmallQuantities(Quantity Most)
{
    private Expression<Func<Order.Draft, bool>> Criteria() => order => order.Lines.All(line => line.Quantity <= Most);
}
