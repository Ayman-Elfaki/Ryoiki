using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;
using Shop.Orders;
using Shop.Orders.Contracts;

namespace Ryoiki.Integration.Tests;

/// <summary>What <c>Ryoiki.Testing</c> offers for events and jobs.</summary>
public sealed class TrackingTests(Postgres postgres)
{
    private static readonly DateTimeOffset _start = ShopApp.Start;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Everything_that_an_action_causes_is_reported()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var customer = Guid.NewGuid();
        var order = Guid.Empty;
        var work = await shop.Services.Track(async () => order = await shop.For(customer).OpenAndPlace(price: 25), cancellationToken: Token);

        var placed = Assert.Single(work.EventsOf<OrderPlaced>());
        Assert.Equal((order, 25m), (placed.OrderId.Value, placed.Total.Value));
        Assert.Empty(work.EventsOf<OrderPlacedV1>());

        // The event queued the job, which is about the same order.
        var receipt = Assert.Single(work.Jobs);
        Assert.Equal(("orders", "send-receipt", 1), (receipt.Module, receipt.Name, receipt.Attempt));
        Assert.Equal((order, customer), (receipt.Read<SendReceipt.Args>().Order.Value, receipt.Read<SendReceipt.Args>().Customer.Value));
        Assert.Equal(["orders.order-placed", "send-receipt"], work.Attempts.Select(attempt => attempt.Name));
        Assert.Empty(work.Failures);
    }

    [Fact]
    public async Task What_was_due_before_does_not_count()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await shop.For(Guid.NewGuid()).OpenAndPlace();

        Assert.Empty((await shop.Services.Track(() => Task.CompletedTask, cancellationToken: Token)).Attempts);
        Assert.Equal(0L, await shop.Scalar<long>("SELECT count(*) FROM orders.outbox WHERE done_at IS NULL"));
    }

    [Fact]
    public async Task Work_that_fails_fails_the_test_unless_that_is_expected()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var client = shop.For(Guid.NewGuid());
        Guid[] orders = [await client.OpenAndPlace(), await client.OpenAndPlace()];

        var failed = await Assert.ThrowsAsync<ExpectationException>(() =>
            shop.Services.Track(() => client.Pay(orders[0], amount: 1), cancellationToken: Token));
        Assert.Contains("1 of 1 attempts failed", failed.Message, StringComparison.Ordinal);
        Assert.Contains("Event billing.payment-received of billing, attempt 1, failed: orders.Fulfilment: payment.too_low", failed.Message, StringComparison.Ordinal);

        var work = await shop.Services.Track(() => client.Pay(orders[1], amount: 1), allowFailures: true, Token);
        Assert.IsType<Delivery.Retry>(Assert.Single(work.Failures).Outcome);
    }

    [Fact]
    public async Task An_attempt_that_failed_is_reported_even_if_a_later_one_succeeds()
    {
        var clock = new FakeTimeProvider(_start);
        var runs = 0;
        await using var app = await BoardApp.Start(postgres, clock: clock, hold: new((_, _) =>
            ++runs == 1 ? throw new InvalidOperationException("Not yet.") : Task.CompletedTask));

        var work = await app.Services.Track(
            async () =>
            {
                await app.Enqueue(jobs => Hold.Enqueue(jobs, new(7), _start));
                await app.Services.RunUntil(_start.AddMinutes(1), clock.SetUtcNow, Token);
            },
            allowFailures: true,
            Token);
        Assert.Equal([1, 2], work.Attempts.Select(attempt => attempt.Attempt));
        Assert.Equal(1, Assert.Single(work.Failures).Attempt);
        var job = Assert.Single(work.Jobs);
        Assert.Equal((new Delivery.Done(), 7), (job.Outcome, job.Read<Hold.Args>().Number));
    }

    [Fact]
    public async Task Jobs_that_run_at_the_same_time_are_all_reported_and_tests_do_not_see_each_other()
    {
        await using var one = await Start();
        await using var two = await Start();
        var work = await Task.WhenAll(Track(one, 1, 2, 3), Track(two, 4, 5));
        Assert.Equal([1, 2, 3], work[0]);
        Assert.Equal([4, 5], work[1]);

        Task<BoardApp> Start() => BoardApp.Start(
            postgres, workers: options => options.Queue("slow", queue => queue.Parallelism = 3), hold: new((_, token) => Task.Delay(50, token)));

        static async Task<int[]> Track(BoardApp app, params int[] numbers)
        {
            var work = await app.Services.Track(
                () => app.Enqueue(jobs =>
                {
                    foreach (var number in numbers)
                    {
                        Hold.Enqueue(jobs, new(number), DateTimeOffset.UtcNow);
                    }
                }),
                cancellationToken: Token);
            return [.. work.Jobs.Select(job => job.Read<Hold.Args>().Number).Order()];
        }
    }

    [Fact]
    public async Task Work_cannot_be_tracked_while_the_workers_take_it()
    {
        await using var app = await BoardApp.Start(postgres, workers: options => options.Enabled = true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Services.Track(() => Task.CompletedTask, cancellationToken: Token));
    }

    /// <summary>The last deadline only exists once the one before it has run.</summary>
    [Fact]
    public async Task Deadlines_run_at_their_own_time_while_time_passes()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        await app.In(async services =>
        {
            services.GetRequiredService<IWorkflowStore<Booking, BookingId>>().Add(Booking.Begin(new(BookingId.New(), _start.AddHours(3))));
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });

        var work = await app.Services.Track(() => app.Services.RunUntil(_start.AddDays(2), clock.SetUtcNow, Token), cancellationToken: Token);
        Assert.Equal(["Booking.Held.Warn", "Booking.Held.Lapse", "Booking.Lapsed.Forget"], work.Jobs.Select(job => job.Name));
        Assert.Equal("Forgotten", await app.Scalar<string>("SELECT state FROM boards.bookings"));
        Assert.Equal(_start.AddDays(2), clock.GetUtcNow());
    }

    [Fact]
    public async Task Recurring_jobs_run_once_for_each_time_that_passes()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        var work = await shop.Services.Track(
            () => shop.Services.RunUntil(_start.AddMinutes(5), shop.Clock.SetUtcNow, Token), cancellationToken: Token);
        Assert.Equal(5, work.Jobs.Count(job => job.Name == "reorder-stock"));
    }

    [Fact]
    public async Task Time_passes_until_the_lease_of_a_host_that_is_gone_is_over()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        await app.Enqueue(jobs => Remind.Enqueue(jobs, new("it"), _start));
        await app.Scalar<object>($"UPDATE boards.jobs SET lease_token = gen_random_uuid(), lease_until = '{_start.AddSeconds(30):O}'");

        Assert.Equal(0, await app.Services.RunUntil(_start.AddSeconds(29), clock.SetUtcNow, Token));
        Assert.Equal(1, await app.Services.RunUntil(_start.AddSeconds(31), clock.SetUtcNow, Token));
    }

    [Fact]
    public async Task Time_only_passes_forward_and_on_the_clock_of_the_application()
    {
        var clock = new FakeTimeProvider(_start);
        await using var app = await BoardApp.Start(postgres, clock: clock);
        await Assert.ThrowsAsync<ExpectationException>(() => app.Services.RunUntil(_start.AddHours(1), _ => { }, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => app.Services.RunUntil(_start.AddHours(-1), clock.SetUtcNow, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_can_be_replaced(bool fails)
    {
        List<Guid> seen = [];
        await using var shop = new ShopApp(await postgres.CreateDatabase(), services: services =>
            services.ReplaceHandler("orders.ScheduleReceipt", (envelope, _) =>
            {
                seen.Add(envelope.Read<OrderPlaced>().OrderId.Value);
                return fails ? throw new InvalidOperationException("No printer.") : Task.CompletedTask;
            }));

        var order = Guid.Empty;
        var work = await shop.Services.Track(async () => order = await shop.For(Guid.NewGuid()).OpenAndPlace(), fails, Token);
        Assert.Equal([order], seen);
        Assert.Empty(work.Jobs);

        // The other handlers of the event are still the real ones.
        Assert.Equal("AwaitingPayment", await shop.Scalar<string>("SELECT state FROM orders.fulfilments"));
        if (fails)
        {
            Assert.Contains("orders.ScheduleReceipt: InvalidOperationException: No printer.", Assert.Single(work.Failures).ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>As the real one, which leaves a proof in the inbox.</summary>
    [Fact]
    public async Task A_replaced_handler_that_is_done_waits_for_no_other()
    {
        var (receipts, fulfilments) = (0, 0);
        await using var shop = new ShopApp(await postgres.CreateDatabase(), services: services => services
            .ReplaceHandler("orders.ScheduleReceipt", (_, _) => Task.FromResult(++receipts))
            .ReplaceHandler("orders.Fulfilment", (_, _) => ++fulfilments == 1 ? throw new InvalidOperationException("Not yet.") : Task.CompletedTask));

        await shop.For(Guid.NewGuid()).OpenAndPlace();
        await shop.Services.RunUntil(_start.AddSeconds(30), shop.Clock.SetUtcNow, Token);
        Assert.Equal((1, 2), (receipts, fulfilments));

        await shop.For(Guid.NewGuid()).OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        Assert.Equal((2, 3), (receipts, fulfilments));
    }

    [Fact]
    public async Task A_job_can_be_replaced()
    {
        List<int> seen = [];
        var batches = 0;
        await using var app = await BoardApp.Start(
            postgres,
            hold: new((_, _) => throw new InvalidOperationException("The real one ran.")),
            replace: services => services
                .ReplaceJob<Hold.Args>("boards.hold", (args, _) =>
                {
                    seen.Add(args.Number);
                    return Task.CompletedTask;
                })
                .ReplaceJob("boards.batch", _ => Task.FromResult(++batches)));

        await app.Services.Track(
            () => app.Enqueue(jobs =>
            {
                Hold.Enqueue(jobs, new(7), DateTimeOffset.UtcNow);
                jobs.Enqueue("batch", null, DateTimeOffset.UtcNow);
            }),
            cancellationToken: Token);
        Assert.Equal([7], seen);
        Assert.Equal(1, batches);
    }

    [Fact]
    public void What_does_not_exist_cannot_be_replaced()
    {
        var services = new ServiceCollection();
        BoardsModule.ConfigureServices(services);
        var job = Assert.Throws<ArgumentException>(() => services.ReplaceJob("boards.hodl", _ => Task.CompletedTask));
        Assert.Contains("There is no job boards.hodl. Known are: ", job.Message, StringComparison.Ordinal);
        Assert.Contains("boards.hold", job.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => services.ReplaceHandler("Timer", (_, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task Clearing_forgets_all_work_but_nothing_else()
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        await shop.For(Guid.NewGuid()).OpenAndPlace();
        await shop.Services.RunDueWork(Token);
        await shop.For(Guid.NewGuid()).OpenAndPlace();

        await shop.Services.ClearWork(Token);
        const string work = "SELECT (SELECT count(*) FROM orders.outbox) + (SELECT count(*) FROM orders.jobs) + (SELECT count(*) FROM orders.inbox) + (SELECT count(*) FROM catalog.jobs)";
        Assert.Equal(0L, await shop.Scalar<long>(work));
        Assert.Equal(2L, await shop.Scalar<long>("SELECT count(*) FROM orders.orders"));
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM orders.fulfilments"));

        // Recurring jobs go on.
        var after = await shop.Services.Track(
            () => shop.Services.RunUntil(_start.AddMinutes(1), shop.Clock.SetUtcNow, Token), cancellationToken: Token);
        Assert.Equal(["reorder-stock"], after.Jobs.Select(job => job.Name));
    }
}
