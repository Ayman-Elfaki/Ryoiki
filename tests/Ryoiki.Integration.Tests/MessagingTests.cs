using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;
using Shop.Billing;
using Shop.Orders;

namespace Ryoiki.Integration.Tests;

public sealed class MessagingTests(Postgres postgres)
{
    private const string Fulfilment = "SELECT state FROM orders.fulfilments";

    private readonly Guid _customer = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Events_committed_before_a_crash_are_delivered_after_it()
    {
        var database = await postgres.CreateDatabase();
        await using (var crashed = new ShopApp(database))
        {
            await crashed.For(_customer).OpenAndPlace();
        }

        await using var restarted = new ShopApp(database);
        Assert.Null(await restarted.Scalar<string>(Fulfilment));
        await restarted.Services.RunDueWork(Token);
        Assert.Equal("AwaitingPayment", await restarted.Scalar<string>(Fulfilment));
    }

    [Fact]
    public async Task A_redelivered_event_changes_the_database_once()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await shop.For(_customer).OpenAndPlace();
        await shop.Services.RunDueWork(Token);

        // As if the worker died after the handlers committed but before it could say so.
        Assert.Equal(1, await shop.Execute("UPDATE orders.outbox SET done_at = NULL"));
        Assert.Equal(1, await shop.Services.RunDueWork(Token));

        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'send-receipt'"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT version FROM orders.fulfilments"));
    }

    [Fact]
    public async Task Two_workers_never_get_the_same_work()
    {
        var database = await postgres.CreateDatabase();
        await using var one = new ShopApp(database);
        await using var two = new ShopApp(database);
        var client = one.For(_customer);
        for (var i = 0; i < 15; i++)
        {
            await client.OpenAndPlace();
        }

        var pumps = new[] { one, two, one, two }.Select(shop => shop.Services.GetRequiredService<OutboxDispatcher<OrdersDb>>().RunOnce(Token));
        Assert.Equal(15, (await Task.WhenAll(pumps)).Sum());
        Assert.Equal(1, await one.Scalar<int>("SELECT max(attempts) FROM orders.outbox"));
        Assert.Equal(15L, await one.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NOT NULL"));
    }

    [Fact]
    public async Task Leased_work_is_left_alone_until_the_lease_expires()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await shop.For(_customer).OpenAndPlace();
        await shop.Execute($"UPDATE orders.outbox SET lease_token = '{Guid.NewGuid()}', lease_until = '{ShopApp.Start.AddMinutes(1):O}'");

        Assert.Equal(0, await shop.Services.RunDueWork(Token));
        shop.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await shop.Services.RunDueWork(Token) > 0);
    }

    [Fact]
    public async Task An_event_that_arrives_too_early_is_retried_and_one_too_late_is_kept_as_dead()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        (await client.Pay(order)).EnsureSuccessStatusCode();

        // The payment overtakes the order.
        var billing = shop.Services.GetRequiredService<OutboxDispatcher<BillingDb>>();
        Assert.Equal(1, await billing.RunOnce(Token));
        Assert.Contains("No Fulfilment", await shop.Scalar<string>("SELECT failure FROM billing.outbox"));

        await shop.Services.RunDueWork(Token);
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>(Fulfilment));
        shop.Clock.Advance(TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Completed", await shop.Scalar<string>(Fulfilment));

        (await client.Pay(order)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        Assert.Contains("Completed does not handle", await shop.Scalar<string>("SELECT failure FROM billing.outbox WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task Work_that_keeps_failing_is_given_up()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 3);
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        (await client.Pay(order, amount: 1)).EnsureSuccessStatusCode();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await shop.Services.RunDueWork(Token);
            shop.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        Assert.Equal(3, await shop.Scalar<int>("SELECT attempts FROM billing.outbox"));
        Assert.Contains("payment.too_low", await shop.Scalar<string>("SELECT failure FROM billing.outbox WHERE dead_at IS NOT NULL"));
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>(Fulfilment));
    }

    [Fact]
    public async Task A_workflow_gives_up_when_its_time_is_over_but_not_after_it_moved_on()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var (paid, unpaid) = (await client.OpenAndPlace(), await client.OpenAndPlace());
        (await client.Pay(paid)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);
        shop.Clock.Advance(TimeSpan.FromMinutes(1));
        await shop.Services.RunDueWork(Token);

        shop.Clock.Advance(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(2));
        await shop.Services.RunDueWork(Token);
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>($"{Fulfilment} WHERE id = '{unpaid}'"));

        shop.Clock.Advance(TimeSpan.FromMinutes(2));
        await shop.Services.RunDueWork(Token);
        Assert.Equal("Abandoned", await shop.Scalar<string>($"{Fulfilment} WHERE id = '{unpaid}'"));
        Assert.Equal("Completed", await shop.Scalar<string>($"{Fulfilment} WHERE id = '{paid}'"));
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task A_recurring_job_runs_once_per_occurrence_on_any_number_of_hosts()
    {
        var database = await postgres.CreateDatabase();
        await using var one = new ShopApp(database);
        await using var two = new ShopApp(database, one.Clock);
        await one.For(_customer).Open();
        one.Clock.Advance(TimeSpan.FromDays(31));
        await one.For(_customer).Open();

        await Task.WhenAll(one.Services.RunDueWork(Token), two.Services.RunDueWork(Token));
        Assert.Equal(1L, await one.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'expire-drafts'"));

        one.Clock.Advance(TimeSpan.FromHours(16));
        await Task.WhenAll(one.Services.RunDueWork(Token), two.Services.RunDueWork(Token));

        Assert.Equal(1L, await one.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'expire-drafts' AND done_at IS NOT NULL AND attempts = 1"));
        Assert.Equal(1L, await one.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Cancelled' AND reason = 'expired'"));
        Assert.Equal(1L, await one.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Draft'"));
    }

    [Fact]
    public async Task The_real_workers_deliver_without_being_driven()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.Enabled = true);
        await shop.For(_customer).OpenAndPlace();

        var waited = Stopwatch.StartNew();
        while (await shop.Scalar<string>(Fulfilment) is null && waited.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(50, Token);
        }

        Assert.Equal("AwaitingPayment", await shop.Scalar<string>(Fulfilment));
    }
}
