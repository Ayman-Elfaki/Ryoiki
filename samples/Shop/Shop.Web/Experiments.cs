using Ryoiki;
using Shop.Orders.Contracts;

namespace Shop.Web;

public sealed record Step(string What, string Expected, string Actual, bool Passed, string? Answer);

public sealed record Experiment(string Title, string Shows, string Part, Func<LabRun, Task> Run)
{
    /// <summary>Changes the time for everyone, so it only runs when asked for by itself.</summary>
    public bool MovesClock { get; init; }
}

/// <summary>One run of an experiment. It uses its own customer and products, and leaves yours alone.</summary>
public sealed class LabRun(ShopClient shop, Action changed)
{
    private readonly List<Step> _steps = [];

    public IReadOnlyList<Step> Steps => _steps;

    public ShopClient Shop => shop;

    public Persona Customer { get; } = Persona.Stranger();

    /// <summary>Calls the shop and compares the answer.</summary>
    public async Task<Reply> Expect(string what, int status, string? code, Task<Reply> call)
    {
        var reply = await call;
        Compare(what, $"{status} {code}".TrimEnd(), $"{reply.Status} {reply.Problem?.Code}".TrimEnd(), reply.Body);
        return reply;
    }

    public void Compare(string what, string expected, string actual, string? answer = null)
    {
        _steps.Add(new Step(what, expected, actual, expected == actual, answer));
        changed();
    }

    /// <summary>Waits for something that an event or a job does later.</summary>
    public async Task Eventually(string what, string expected, Func<Task<string>> look)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(45);
        var actual = await look();
        while (actual != expected && DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(500);
            actual = await look();
        }

        Compare(what, expected, actual);
    }

    /// <summary>Something the experiment needs but is not about.</summary>
    public async Task<Reply> Prepare(Task<Reply> call)
    {
        var reply = await call;
        return reply.Ok ? reply : throw new InvalidOperationException($"Could not prepare the experiment. {reply.Status} {reply.Problem?.Text}");
    }

    public async Task<OrderId> Draft(params object[] lines)
    {
        var order = (await Prepare(shop.Post("/orders", new { }, Customer))).Read<Opened>().Id;
        if (lines.Length > 0)
        {
            await Prepare(shop.Post($"/orders/{order}/lines", new { Lines = lines }, Customer));
        }

        return order;
    }

    public async Task<OrderId> Placed(params object[] lines)
    {
        var order = await Draft(lines);
        await Prepare(shop.Post($"/orders/{order}/place", null, Customer));
        return order;
    }

    public async Task<OrderDetails> Order(OrderId id) => (await Prepare(shop.Get($"/orders/{id}", Customer))).Read<OrderDetails>();

    /// <summary>Lists a product, and takes it off the shelf when the experiment is over.</summary>
    public async Task WithProduct(int stock, Func<string, Guid, Task> run)
    {
        var sku = $"LAB-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var id = (await Prepare(shop.Post("/products", new { Sku = sku, Name = "Lab sample", Category = "Equipment", Price = 10, Stock = stock }, Persona.Sam)))
            .Read<Listed>().Id;
        try
        {
            await run(sku, id);
        }
        finally
        {
            await shop.Delete($"/products/{id}", Persona.Sam);
        }
    }

    public async Task<string> Stock(string sku) => (await Find(sku))?.Stock.ToString() ?? "not for sale";

    public async Task<ProductItem?> Find(string sku) =>
        (await Prepare(shop.Get($"/products?search={sku}"))).Read<Page<ProductItem>>().Items.SingleOrDefault();

    public static object Line(string sku = "LAB-LINE", int quantity = 1, decimal price = 10) => new { Sku = sku, Quantity = quantity, Price = price };

    private sealed record Listed(Guid Id);
}

public static class Experiments
{
    public static IReadOnlyList<Experiment> All { get; } =
    [
        new("Every mistake at once", "Four fields are wrong. The answer names all four instead of the first.", "[Value<T>] and Validation", async run =>
        {
            var reply = await run.Expect("List a product with four invalid fields", 400, "validation", run.Shop.Post(
                "/products", new { Sku = "not a sku!", Name = "", Category = "Tea", Price = 1.234, Stock = 0 }, Persona.Sam));
            run.Compare("Fields named in the answer", "name, price, sku, stock", string.Join(", ", (reply.Problem?.Errors?.Keys ?? []).Order()));
        }),

        new("Strangers", "Three ways to be refused, depending on what the feature may reveal.", "[Require<T>] and [Load<DraftOwnedBy>]", async run =>
        {
            var order = await run.Draft(LabRun.Line());
            await run.Expect("Open an order without signing in", 403, "forbidden", run.Shop.Post("/orders", new { }, Persona.Nobody));
            await run.Expect("Bob places it: the policy sees the order and says no", 403, "forbidden", run.Shop.Post($"/orders/{order}/place", null, Persona.Bob));
            await run.Expect("Bob adds a line: the specification does not find it", 404, "not_found", run.Shop.Post(
                $"/orders/{order}/lines", new { Lines = new[] { LabRun.Line() } }, Persona.Bob));
        }),

        new("Two policies", "Staff may restock. More than 100 units also need a manager.", "[Require<Staff>, Require<ManagerForLargeAmounts>]", run =>
            run.WithProduct(10, async (_, id) =>
            {
                await run.Expect("Sam restocks 100", 204, null, run.Shop.Post($"/products/{id}/restock", new { Units = 100 }, Persona.Sam));
                await run.Expect("Sam restocks 101", 403, "forbidden", run.Shop.Post($"/products/{id}/restock", new { Units = 101 }, Persona.Sam));
                await run.Expect("Mia restocks 101", 204, null, run.Shop.Post($"/products/{id}/restock", new { Units = 101 }, Persona.Mia));
            })),

        new("Rules and states", "A broken rule and a wrong state are different answers.", "DomainError and Error.Conflict", async run =>
        {
            var empty = await run.Draft();
            await run.Expect("Place an empty order", 422, "order.empty", run.Shop.Post($"/orders/{empty}/place", null, run.Customer));
            var placed = await run.Placed(LabRun.Line());
            await run.Expect("Place an order twice", 409, "conflict", run.Shop.Post($"/orders/{placed}/place", null, run.Customer));
        }),

        new("Lost race", "Ten requests change one draft at the same moment. Whoever comes too late is told, and no line disappears.", "Aggregate versions", async run =>
        {
            var order = await run.Draft();
            var replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(number => run.Shop.Post(
                $"/orders/{order}/lines", new { Lines = new[] { LabRun.Line($"LAB-{number}") } }, run.Customer)));
            var added = replies.Count(reply => reply.Ok);
            run.Compare($"Answers: {added} accepted, {10 - added} refused", "only 204 and 409", replies.All(reply => reply.Status is 204 or 409)
                ? "only 204 and 409" : string.Join(", ", replies.Select(reply => reply.Status).Distinct()));
            run.Compare("Lines in the draft", added.ToString(), (await run.Order(order)).Lines.Count.ToString());
        }),

        new("Two people, one form", "Both look at the same product. Mia saves her price first, so Sam is told instead of silently undoing it.", "[Load(Version = …)]", run =>
            run.WithProduct(10, async (sku, id) =>
            {
                var seen = (await run.Find(sku))!.Version;
                await run.Expect("Mia changes the price", 204, null, run.Shop.Put($"/products/{id}/price", new { Price = 12, Version = seen }, Persona.Mia));
                await run.Expect("Sam saves what he looked at before", 409, "conflict", run.Shop.Put($"/products/{id}/price", new { Price = 9, Version = seen }, Persona.Sam));
            })),

        new("The same request twice", "The client picks the ID of the order. When the first answer gets lost it asks again, and there is still one order.", "[Load] Order.Draft? order", async run =>
        {
            var order = OrderId.New();
            await run.Expect("Open an order", 204, null, run.Shop.Put($"/orders/{order}", new { }, run.Customer));
            await run.Expect("Open it again", 204, null, run.Shop.Put($"/orders/{order}", new { }, run.Customer));
            run.Compare("Orders", "1", (await run.Prepare(run.Shop.Get("/orders", run.Customer))).Read<Page<OrderItem>>().Items.Count.ToString());
            await run.Expect("Bob asks for the same ID", 404, "not_found", run.Shop.Put($"/orders/{order}", new { }, Persona.Bob));
        }),

        new("Both or neither", "Merging would give one draft 51 lines, which is too many. So the other draft is not cancelled either.", "(Decision, Decision)", async run =>
        {
            var full = await run.Draft([.. Enumerable.Range(0, 50).Select(number => LabRun.Line($"LAB-{number}"))]);
            var other = await run.Draft(LabRun.Line());
            await run.Expect("Merge 1 line into 50", 422, "order.too_many_lines", run.Shop.Post($"/orders/{full}/merge", new { From = other }, run.Customer));
            run.Compare("The other draft", "Draft with 1 line", await run.Order(other) is { } left ? $"{left.State} with {left.Lines.Count} line" : "");

            var small = await run.Draft(LabRun.Line());
            await run.Expect("Merge 1 line into 1", 204, null, run.Shop.Post($"/orders/{small}/merge", new { From = other }, run.Customer));
            run.Compare("Both drafts", "Draft with 2, Cancelled", $"{(await run.Order(small)).State} with {(await run.Order(small)).Lines.Count}, {(await run.Order(other)).State}");
        }),

        new("One SKU, one product", "A rule about all products belongs to the database. Its refusal becomes a normal answer.", "OnRowsConfigured", run =>
            run.WithProduct(10, async (sku, _) => await run.Expect("List the same SKU in lower case", 409, "product.sku_taken", run.Shop.Post(
                "/products", new { Sku = sku.ToLowerInvariant(), Name = "Copy", Category = "Tea", Price = 5, Stock = 5 }, Persona.Sam)))),

        new("From order to stock", "Placing an order raises an event. The catalog module hears it and sets the units aside.", "[Event], [On] and [Job]", run =>
            run.WithProduct(30, async (sku, _) =>
            {
                await run.Placed(LabRun.Line(sku, 10));
                await run.Eventually("Units left of 30 after an order of 10", "20", () => run.Stock(sku));
            })),

        new("Drafts follow the price", "A new price reaches the draft, but not the order that was placed before.", "PriceChanged and reprice-drafts", run =>
            run.WithProduct(30, async (sku, id) =>
            {
                var (draft, placed) = (await run.Draft(LabRun.Line(sku)), await run.Placed(LabRun.Line(sku)));

                await run.Expect("Sam changes the price from 10 to 12.50", 204, null, run.Shop.Put($"/products/{id}/price", new { Price = 12.5 }, Persona.Sam));
                await run.Eventually("Total of the draft", "€12.50", async () => (await run.Order(draft)).Total.Euro());
                run.Compare("Total of the placed order", "€10.00", (await run.Order(placed)).Total.Euro());

                // The reservation may have met the new price, and then it needs a second attempt.
                await run.Eventually("Units left of 30", "29", () => run.Stock(sku));
            })),

        new("Paid once", "The answer to a payment got lost, so the same request comes three times. It has the same key, so one payment is received and all get its answer.", "[Feature(…, Idempotent = true)]", async run =>
        {
            var order = await run.Placed(LabRun.Line());
            await run.Eventually("The workflow", "AwaitingPayment", async () => (await run.Order(order)).Fulfilment ?? "not started");
            var key = $"{Guid.NewGuid()}";
            var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => run.Shop.Post("/payments", new { Order = order, Amount = 10 }, run.Customer, key)));
            run.Compare("Different answers", "200 and one body", $"{string.Join(", ", replies.Select(reply => reply.Status).Distinct())} and {(replies.Select(reply => reply.Body).Distinct().Count() == 1 ? "one body" : "several")}");
            run.Compare("Payments of the order", "1", (await run.Prepare(run.Shop.Get($"/payments?order={order}", run.Customer))).Read<PaymentList>().Payments.Count.ToString());
            await run.Expect("The same key with another amount", 422, "idempotency.key_reused", run.Shop.Post("/payments", new { Order = order, Amount = 5 }, run.Customer, key));
        }),

        new("Paid too little", "The payment is saved, but the workflow refuses its event. After 4 attempts, about 20 seconds, it is dead work that someone has to look at.", "Outbox, retries and dead work", async run =>
        {
            var before = await Dead(run);
            var order = await run.Placed(LabRun.Line());
            await run.Eventually("The workflow", "AwaitingPayment", async () => (await run.Order(order)).Fulfilment ?? "not started");
            await run.Expect("Pay 1 of 10", 200, null, run.Shop.Post("/payments", new { Order = order, Amount = 1 }, run.Customer, $"{Guid.NewGuid()}"));
            await run.Eventually("Failed deliveries of the event", "4", async () => (await run.Prepare(run.Shop.Get("/demo/events")))
                .Read<IReadOnlyList<DeliveredEvent>>().Count(delivered => delivered.Payload.Contains(order.ToString()!) && delivered.Outcome is "retry" or "dead").ToString());
            await run.Eventually("Dead work in the outbox of billing", "more than before", async () => await Dead(run) > before ? "more than before" : "as before");
            run.Compare("The workflow", "AwaitingPayment", (await run.Order(order)).Fulfilment ?? "not started");
        }),

        new("An event from last year", "Version 1 of OrderPlaced has no products. Nothing raises it any more, but one that was saved before the upgrade still arrives. Its order is made up, so three days later there is none to cancel, and that ends as dead work.", "[Event(Version = 2)]", async run =>
        {
            var order = (await run.Expect("Put a version 1 event in the outbox", 200, null, run.Shop.Post("/demo/old-event"))).Read<OldEvent>().Order;
            await run.Eventually("Its delivery", "version 1 done", async () => (await run.Prepare(run.Shop.Get("/demo/events"))).Read<IReadOnlyList<DeliveredEvent>>()
                .FirstOrDefault(delivered => delivered.Payload.Contains(order.ToString()!)) is { } found ? $"version {found.Version} {found.Outcome}" : "waiting");
        }),

        new("Two days later", "Nobody has paid yet. The workflow sends a reminder and goes on waiting.", "[On(At = …)]", run =>
            run.WithProduct(30, async (sku, _) =>
            {
                var order = await run.Placed(LabRun.Line(sku, 10));
                await run.Eventually("The workflow", "AwaitingPayment", async () => (await run.Order(order)).Fulfilment ?? "not started");
                await run.Expect("Move the clock 49 hours", 200, null, run.Shop.Post("/demo/clock", new { Hours = 49 }));
                await run.Eventually("The reminder", "sent", async () => (await run.Prepare(run.Shop.Get("/demo/events"))).Read<IReadOnlyList<DeliveredEvent>>()
                    .Any(delivered => delivered.Name == "orders.payment-due-soon" && delivered.Payload.Contains(order.ToString()!)) ? "sent" : "waiting");
                run.Compare("The workflow", "AwaitingPayment", (await run.Order(order)).Fulfilment ?? "not started");
            }))
        {
            MovesClock = true,
        },

        new("Three days later", "Nobody pays. The workflow gives up, the order is cancelled and its units are for sale again.", "[On(After = …)]", run =>
            run.WithProduct(30, async (sku, _) =>
            {
                var order = await run.Placed(LabRun.Line(sku, 10));
                await run.Eventually("Units left of 30", "20", () => run.Stock(sku));
                await run.Eventually("The workflow", "AwaitingPayment", async () => (await run.Order(order)).Fulfilment ?? "not started");
                await run.Expect("Move the clock 73 hours", 200, null, run.Shop.Post("/demo/clock", new { Hours = 73 }));
                await run.Eventually("The order", "Cancelled, not paid", async () => await run.Order(order) is { State: "Cancelled" } cancelled ? $"Cancelled, {cancelled.Reason}" : "Placed");
                await run.Eventually("Units left of 30", "30", () => run.Stock(sku));
            }))
        {
            MovesClock = true,
        },
    ];

    private static async Task<int> Dead(LabRun run) => (await run.Prepare(run.Shop.Get("/demo/queues"))).Read<IReadOnlyList<WorkQueue>>()
        .Single(queue => queue is { Module: "billing", Name: "outbox" }).Dead;
}
