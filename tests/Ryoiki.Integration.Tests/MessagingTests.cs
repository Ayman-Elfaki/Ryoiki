using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;
using Shop.Billing;
using Shop.Orders;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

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
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.fulfilment_history"));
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
    public async Task Every_item_of_a_slow_batch_gets_a_whole_lease_and_one_attempt()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 5);
        List<TimeSpan> leases = [];
        var dispatcher = Dispatcher(shop, async _ =>
        {
            leases.Add(await shop.Scalar<DateTime>("SELECT min(lease_until) FROM orders.outbox WHERE attempts = 1 AND done_at IS NULL") - shop.Clock.GetUtcNow().UtcDateTime);
            shop.Clock.Advance(TimeSpan.FromSeconds(40));
            return new Delivery.Done();
        });

        Assert.Equal(5, await dispatcher.RunOnce(Token));
        Assert.All(leases, lease => Assert.Equal(TimeSpan.FromMinutes(1), lease));
        Assert.Equal(5L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NOT NULL AND attempts = 1"));
    }

    [Fact]
    public async Task Work_that_another_worker_took_over_is_neither_run_nor_counted()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 3);
        var runs = 0;
        var dispatcher = Dispatcher(shop, async _ =>
        {
            runs++;
            await shop.Execute($"UPDATE orders.outbox SET lease_token = '{Guid.NewGuid()}' WHERE attempts = 0");
            return new Delivery.Done();
        });

        Assert.Equal(1, await dispatcher.RunOnce(Token));
        Assert.Equal(1, runs);
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE attempts = 0 AND done_at IS NULL"));
    }

    [Fact]
    public async Task Work_that_kills_its_worker_every_time_is_given_up()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 1);
        // As many workers as allowed started it and none lived to report back.
        await shop.Execute($"UPDATE orders.outbox SET attempts = {new WorkerOptions().MaxAttempts}, lease_token = '{Guid.NewGuid()}', lease_until = '{ShopApp.Start:O}'");
        var runs = 0;
        var dispatcher = Dispatcher(shop, _ =>
        {
            runs++;
            return Task.FromResult<Delivery>(new Delivery.Done());
        });

        await dispatcher.RunOnce(Token);
        Assert.Equal(0, runs);
        Assert.Contains("16 attempts", await shop.Scalar<string>("SELECT failure FROM orders.outbox WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task Events_of_one_decision_are_delivered_in_the_order_they_were_raised()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 20);
        List<string> reasons = [];
        await Dispatcher(shop, envelope =>
        {
            reasons.Add(envelope.Read<OrderCancelled>().Reason);
            return Task.FromResult<Delivery>(new Delivery.Done());
        }).RunOnce(Token);

        Assert.Equal(Enumerable.Range(0, 20).Select(i => i.ToString()), reasons);
    }

    [Fact]
    public async Task A_job_that_cannot_be_scheduled_does_not_hold_back_the_others()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var runs = 0;
        JobDefinition[] jobs =
        [
            new("orders", "broken", "99 99 * * *", null, (_, _, _) => throw new InvalidOperationException()),
            new("orders", "fine", null, TimeSpan.FromHours(1), (_, _, _) =>
            {
                runs++;
                return Task.FromResult<Delivery>(new Delivery.Done());
            }),
        ];
        var runner = new JobRunner<OrdersDb>(
            shop.Services.GetRequiredService<IServiceScopeFactory>(), shop.Clock, new WorkerOptions(), jobs, NullLogger<JobRunner<OrdersDb>>.Instance);

        await runner.RunOnce(Token);
        shop.Clock.Advance(TimeSpan.FromHours(1));
        await runner.RunOnce(Token);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_job_that_hangs_is_stopped_with_its_lease_and_the_others_run()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var runs = 0;
        var runner = Runner(shop, new WorkerOptions(),
            new("orders", "hangs", null, TimeSpan.FromHours(1), async (_, _, token) =>
            {
                shop.Clock.Advance(TimeSpan.FromSeconds(61));
                await Task.Delay(Timeout.Infinite, token);
                return new Delivery.Done();
            }),
            new("orders", "fine", null, TimeSpan.FromHours(1), (_, _, _) =>
            {
                runs++;
                return Task.FromResult<Delivery>(new Delivery.Done());
            }));

        await runner.RunOnce(Token);
        shop.Clock.Advance(TimeSpan.FromHours(1));
        await runner.RunOnce(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        await runner.RunOnce(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Equal(1, runs);
        Assert.Contains("lease of 00:01:00", await shop.Scalar<string>("SELECT failure FROM orders.jobs WHERE name = 'hangs' AND attempts > 0 AND done_at IS NULL"));
    }

    [Fact]
    public async Task A_handler_that_hangs_does_not_keep_the_event_from_the_others()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 1);
        var (hung, handled) = (0, 0);
        var row = await shop.Scalar<string>("SELECT name FROM orders.outbox LIMIT 1");
        var transport = new InProcessTransport(
            [
                new(row, 1, "hangs", async (_, _, token) =>
                {
                    hung++;
                    shop.Clock.Advance(TimeSpan.FromSeconds(61));
                    await Task.Delay(Timeout.Infinite, token);
                    return new Delivery.Done();
                }),
                new(row, 1, "fine", (_, _, _) =>
                {
                    handled++;
                    return Task.FromResult<Delivery>(new Delivery.Done());
                }),
            ],
            shop.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<InProcessTransport>.Instance);
        var dispatcher = new OutboxDispatcher<OrdersDb>(
            shop.Services.GetRequiredService<IServiceScopeFactory>(), shop.Clock, new WorkerOptions(), transport, NullLogger<OutboxDispatcher<OrdersDb>>.Instance);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal(1, await dispatcher.RunOnce(Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
            shop.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal((2, 1), (hung, handled));
        Assert.Equal(2, await shop.Scalar<int>("SELECT attempts FROM orders.outbox WHERE done_at IS NULL"));
    }

    [Fact]
    public async Task A_recurring_job_that_keeps_failing_leaves_one_dead_run_until_it_succeeds()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var (runs, fails) = (0, true);
        var runner = Runner(shop, new WorkerOptions { MaxAttempts = 3 }, new JobDefinition("orders", "often", null, TimeSpan.FromMinutes(1), (_, _, _) =>
        {
            runs++;
            return Task.FromResult<Delivery>(fails ? new Delivery.Retry("Still broken.") : new Delivery.Done());
        }));
        const string open = "SELECT count(*) FROM orders.jobs WHERE name = 'often' AND done_at IS NULL AND dead_at IS NULL";
        const string dead = "SELECT count(*) FROM orders.jobs WHERE name = 'often' AND dead_at IS NOT NULL";

        for (var minute = 0; minute < 20; minute++)
        {
            await runner.RunOnce(Token);
            Assert.InRange(await shop.Scalar<long>(open), 0, 1);
            shop.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.InRange(runs, 12, 20);
        Assert.Equal(1L, await shop.Scalar<long>(dead));

        fails = false;
        for (var minute = 0; minute < 3; minute++)
        {
            await runner.RunOnce(Token);
            shop.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(0L, await shop.Scalar<long>(dead));
    }

    [Fact]
    public async Task Runs_of_a_recurring_job_do_not_overlap()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var runs = 0;
        JobRunner<OrdersDb>? other = null;
        var job = new JobDefinition("orders", "often", null, TimeSpan.FromSeconds(20), async (_, _, _) =>
        {
            // Within the lease of the first run, so nothing but the schedule could start a second one.
            for (var i = runs++; i < 2 && runs == 1; i++)
            {
                shop.Clock.Advance(TimeSpan.FromSeconds(25));
                await other!.RunOnce(Token);
            }

            return new Delivery.Done();
        });
        var runner = Runner(shop, new WorkerOptions(), job);
        other = Runner(shop, new WorkerOptions(), job);

        await runner.RunOnce(Token);
        shop.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await runner.RunOnce(Token));
        Assert.Equal(1, runs);
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'often' AND done_at IS NOT NULL AND attempts = 1"));
    }

    private static JobRunner<OrdersDb> Runner(ShopApp shop, WorkerOptions options, params JobDefinition[] jobs) => new(
        shop.Services.GetRequiredService<IServiceScopeFactory>(), shop.Clock, options, jobs, NullLogger<JobRunner<OrdersDb>>.Instance);

    [Fact]
    public async Task Work_that_ended_during_a_shutdown_is_recorded()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 1);
        using var stopping = new CancellationTokenSource();
        var dispatcher = Dispatcher(shop, _ =>
        {
            stopping.Cancel();
            return Task.FromResult<Delivery>(new Delivery.Done());
        });

        Assert.Equal(1, await dispatcher.RunOnce(stopping.Token));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NOT NULL"));
    }

    [Fact]
    public async Task Work_that_a_shutdown_interrupts_is_given_back_without_an_attempt()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await Publish(shop, 3);
        using var stopping = new CancellationTokenSource();
        var runs = 0;
        var dispatcher = Dispatcher(shop, _ =>
        {
            if (++runs == 2)
            {
                stopping.Cancel();
                stopping.Token.ThrowIfCancellationRequested();
            }

            return Task.FromResult<Delivery>(new Delivery.Done());
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunOnce(stopping.Token));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NOT NULL AND attempts = 1"));
        Assert.Equal(2L, await shop.Scalar<long>(
            "SELECT count(*) FROM orders.outbox WHERE done_at IS NULL AND attempts = 0 AND lease_token IS NULL AND lease_until IS NULL"));

        // Nobody has to wait for the leases to expire.
        Assert.Equal(2, await dispatcher.RunOnce(Token));
    }

    [Fact]
    public async Task A_job_that_this_host_does_not_know_yet_is_left_for_another_one()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 2);
        await shop.In(async services =>
        {
            services.GetRequiredKeyedService<IJobScheduler>("orders").Enqueue("from-the-next-version", null, ShopApp.Start);
            return await services.GetRequiredKeyedService<IUnitOfWork>("orders").Commit(Token);
        });

        const string Dead = "SELECT count(*) FROM orders.jobs WHERE name = 'from-the-next-version' AND dead_at IS NOT NULL";
        await shop.Services.RunDueWork(Token);
        Assert.Equal(0L, await shop.Scalar<long>(Dead));

        shop.Clock.Advance(TimeSpan.FromMinutes(5));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(1L, await shop.Scalar<long>(Dead));
        Assert.Contains("No job is named", await shop.Scalar<string>("SELECT failure FROM orders.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task A_cancellation_that_is_not_a_shutdown_does_not_stop_the_workers()
    {
        var interrupt = new CancelFirstClaim();
        await using var shop = new ShopApp(
            await postgres.CreateDatabase(), workers: options => options.Enabled = true,
            services: services => services.ConfigureDbContext<OrdersDb>(options => options.AddInterceptors(interrupt)));
        await shop.For(_customer).OpenAndPlace();

        await Eventually(async () => await shop.Scalar<string>(Fulfilment) == "AwaitingPayment");
        Assert.True(interrupt.Happened);
    }

    private sealed class CancelFirstClaim : DbCommandInterceptor
    {
        private int _happened;

        public bool Happened => _happened > 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("orders.outbox", StringComparison.Ordinal)
            && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && Interlocked.Exchange(ref _happened, 1) == 0
                ? throw new TaskCanceledException("A timeout, for example.")
                : new(result);
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "It did not happen in time.");
            await Task.Delay(50, Token);
        }
    }

    [Fact]
    public async Task Finished_work_is_deleted_when_its_time_is_over_and_the_rest_is_kept()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.KeepDone = TimeSpan.FromDays(1));
        await shop.For(_customer).OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        const string finished = "SELECT (SELECT count(*) FROM orders.outbox) + (SELECT count(*) FROM orders.inbox) + (SELECT count(*) FROM orders.jobs WHERE done_at IS NOT NULL)";
        Assert.Equal(5L, await shop.Scalar<long>(finished));

        shop.Clock.Advance(TimeSpan.FromHours(23));
        await shop.Services.RunDueWork(Token);
        Assert.True(await shop.Scalar<long>(finished) >= 5);

        await shop.Execute("UPDATE orders.jobs SET dead_at = due_at WHERE name = 'Fulfilment.AwaitingPayment.GiveUp'");
        shop.Clock.Advance(TimeSpan.FromHours(2));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(0L, await shop.Scalar<long>("SELECT (SELECT count(*) FROM orders.outbox) + (SELECT count(*) FROM orders.inbox) + (SELECT count(*) FROM orders.jobs WHERE name IN ('send-receipt', 'remind-of-draft'))"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task Health_reports_overdue_and_dead_work()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        Assert.Equal("Healthy", await client.GetStringAsync("/health", Token));

        await client.OpenAndPlace();
        shop.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("Degraded", await client.GetStringAsync("/health", Token));

        await shop.Services.RunDueWork(Token);
        Assert.Equal("Healthy", await client.GetStringAsync("/health", Token));
        await shop.Execute("UPDATE orders.outbox SET done_at = NULL, dead_at = due_at");
        Assert.Equal("Degraded", await client.GetStringAsync("/health", Token));
    }

    [Fact]
    public async Task Background_work_belongs_to_the_trace_that_caused_it()
    {
        ConcurrentQueue<Activity> activities = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is Telemetry.Name or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var order = await client.Open();
        (await client.AddLine(order, "A")).EnsureSuccessStatusCode();
        var trace = ActivityTraceId.CreateRandom();
        client.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        (await client.Place(order)).EnsureSuccessStatusCode();
        await shop.Services.RunDueWork(Token);

        // The feature, the event it raised, and the job that a handler of that event queued.
        Assert.Equal(
            ["orders orders.order-placed", "orders send-receipt", "orders.PlaceOrder"],
            activities.Where(activity => activity.Source.Name == Telemetry.Name && activity.TraceId == trace)
                .Select(activity => activity.OperationName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Work_that_is_given_up_is_measured_as_dead(int attemptsThatNeverEnded)
    {
        ConcurrentQueue<Activity> activities = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Telemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 1);
        await shop.For(_customer).OpenAndPlace();
        var trace = ActivityTraceId.CreateRandom();
        await shop.Execute($"UPDATE orders.outbox SET event_version = 7, attempts = {attemptsThatNeverEnded}, trace_parent = '00-{trace}-{ActivitySpanId.CreateRandom()}-01'");

        await shop.Services.RunDueWork(Token);
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE dead_at IS NOT NULL"));
        Assert.Equal("dead", Assert.Single(activities, activity => activity.TraceId == trace).GetTagItem("ryoiki.outcome"));
    }

    [Fact]
    public async Task An_event_in_a_version_that_nobody_handles_any_more_is_kept()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 1);
        await shop.For(_customer).OpenAndPlace();
        await shop.Execute("UPDATE orders.outbox SET event_version = 7");

        await shop.Services.RunDueWork(Token);
        Assert.Contains("version 7", await shop.Scalar<string>("SELECT failure FROM orders.outbox WHERE dead_at IS NOT NULL"));
    }

    /// <summary>Saves one new order whose decision raises this many numbered events.</summary>
    private static Task Publish(ShopApp shop, int events) => shop.In(async services =>
    {
        var id = OrderId.New();
        var decision = Enumerable.Range(0, events).Aggregate(
            Order.Open(id, CustomerId.New(), null, ShopApp.Start),
            (current, i) => current.Raise(new OrderCancelled(id, i.ToString())));
        Assert.True(services.GetRequiredService<IAggregateStore<Order, OrderId>>().Add(decision).Succeeded);
        Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("orders").Commit(Token)).Succeeded);
    });

    private static OutboxDispatcher<OrdersDb> Dispatcher(ShopApp shop, Func<EventEnvelope, Task<Delivery>> handle) => new(
        shop.Services.GetRequiredService<IServiceScopeFactory>(), shop.Clock, new WorkerOptions(), new Transport(handle),
        NullLogger<OutboxDispatcher<OrdersDb>>.Instance);

    private sealed class Transport(Func<EventEnvelope, Task<Delivery>> handle) : IEventTransport
    {
        public Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken) => handle(envelope);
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
        Assert.Equal("Cancelled", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{unpaid}'"));
        Assert.Equal("Placed", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{paid}'"));
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE dead_at IS NOT NULL"));
    }

    [Fact]
    public async Task An_order_shows_the_steps_of_its_payment_until_a_month_after_its_end()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var (paid, unpaid) = (await client.OpenAndPlace(), await client.OpenAndPlace());
        await shop.Services.RunDueWork(Token);
        shop.Clock.Advance(TimeSpan.FromHours(1));
        await client.Pay(paid);
        foreach (var day in new[] { 0.5, 2, 3 })
        {
            shop.Clock.SetUtcNow(ShopApp.Start.AddDays(day));
            await shop.Services.RunDueWork(Token);
        }

        string[] completed = ["AwaitingPayment orders.order-placed 00:00:00", "Completed billing.payment-received 12:00:00"];
        Assert.Equal(completed, await Steps(paid));
        Assert.Equal(
            [
                "AwaitingPayment orders.order-placed 00:00:00",
                "AwaitingPayment Fulfilment.AwaitingPayment.Remind 2.00:00:00",
                "Abandoned Fulfilment.AwaitingPayment.GiveUp 3.00:00:00",
            ],
            await Steps(unpaid));

        // A paid one has not ended, because it may still have to refund.
        shop.Clock.SetUtcNow(ShopApp.Start.AddDays(34));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(completed, await Steps(paid));
        Assert.Empty(await Steps(unpaid));

        async Task<List<string>> Steps(Guid order) => [.. (await (await client.GetAsync($"/orders/{order}", Token)).Json()).GetProperty("steps").EnumerateArray()
            .Select(step => $"{step.GetProperty("state")} {step.GetProperty("cause")} {step.GetProperty("at").GetDateTimeOffset() - ShopApp.Start}")];
    }

    /// <summary>The workflow has given up, but the order is not cancelled yet when the customer changes it.</summary>
    [Fact]
    public async Task An_order_that_is_replaced_after_the_workflow_gave_up_leaves_nothing_dead()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(_customer);
        var order = await client.OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        await shop.Execute("UPDATE orders.fulfilments SET state = 'Abandoned'");
        (await client.PostAsync($"/orders/{order}/change", null, Token)).EnsureSuccessStatusCode();

        await shop.Services.RunDueWork(Token);
        Assert.Equal("Abandoned", await shop.Scalar<string>(Fulfilment));
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NULL"));
        Assert.Contains("any more", await shop.Scalar<string>("SELECT reason FROM orders.inbox WHERE handler = 'orders.Fulfilment' AND outcome = 'Skipped'"));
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
    public async Task A_job_skips_what_changed_in_the_middle_of_its_batch_and_is_done()
    {
        var database = await postgres.CreateDatabase();
        var meddler = new Meddler();
        await using var shop = new ShopApp(
            database, services: services => services.ConfigureDbContext<OrdersDb>(options => options.AddInterceptors(meddler)));
        var client = shop.For(_customer);
        Guid[] orders = [await client.Open(), await client.Open(), await client.Open()];
        shop.Clock.Advance(TimeSpan.FromDays(31));
        await shop.Services.RunDueWork(Token);

        meddler.Meddle = () => shop.Execute($"UPDATE orders.orders SET version = version + 1 WHERE id = '{orders[1]}'");
        shop.Clock.Advance(TimeSpan.FromHours(16));
        await shop.Services.RunDueWork(Token);

        Assert.Null(meddler.Meddle);
        Assert.Equal("Draft", await shop.Scalar<string>($"SELECT state FROM orders.orders WHERE id = '{orders[1]}'"));
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders WHERE state = 'Cancelled'"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.jobs WHERE name = 'expire-drafts' AND done_at IS NOT NULL AND attempts = 1"));
    }

    /// <summary>Does something right before the first order is written.</summary>
    private sealed class Meddler : DbCommandInterceptor
    {
        public Func<Task>? Meddle { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Meddle is { } meddle && command.CommandText.Contains("UPDATE orders.orders", StringComparison.Ordinal))
            {
                Meddle = null;
                await meddle();
            }

            return result;
        }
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
