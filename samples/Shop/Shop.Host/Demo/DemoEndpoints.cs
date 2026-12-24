using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Ryoiki.EntityFrameworkCore;
using Shop.Billing;
using Shop.Catalog;
using Shop.Orders;
using Shop.Orders.Contracts;

namespace Shop.Host.Demo;

/// <summary>
/// What the operations page needs. Only mapped in development, because it shows and changes everything without asking
/// who is there.
/// </summary>
public static class DemoEndpoints
{
    private const int Shown = 25;

    public sealed record Clock(DateTimeOffset Now, TimeSpan Ahead);

    public sealed record Advance(double Hours);

    public sealed record Queue(string Module, string Name, int Waiting, int Done, int Dead, IReadOnlyList<Work> Latest);

    public sealed record Work(
        Guid Id, string Name, string State, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset DueAt, string? Failure, string? TraceId);

    public static void MapDemo(this IEndpointRouteBuilder endpoints)
    {
        var demo = endpoints.MapGroup("/demo").WithTags("demo");

        demo.MapGet("/clock", (DemoClock clock) => new Clock(clock.GetUtcNow(), clock.Ahead));
        demo.MapPost("/clock", (Advance advance, DemoClock clock) =>
        {
            if (advance.Hours is not (> 0 and <= 24 * 366))
            {
                return Results.BadRequest();
            }

            clock.Advance(TimeSpan.FromHours(advance.Hours));
            return Results.Ok(new Clock(clock.GetUtcNow(), clock.Ahead));
        });

        demo.MapGet("/events", (EventFeed feed) => feed.Latest);

        demo.MapGet("/queues", async (IServiceProvider services, CancellationToken cancellationToken) =>
        {
            List<Queue> queues = [];
            foreach (var (module, db) in Databases(services))
            {
                queues.Add(await Read<OutboxRow>(module, "outbox", db, cancellationToken));
                queues.Add(await Read<JobRow>(module, "jobs", db, cancellationToken));
            }

            return queues;
        });

        demo.MapPost("/queues/{module}/{queue}/{id:guid}/retry", async (
            string module, string queue, Guid id, IServiceProvider services, DemoClock clock, CancellationToken cancellationToken) =>
            Databases(services).FirstOrDefault(entry => entry.Module == module).Db is { } db
            && await (queue == "outbox"
                ? Retry<OutboxRow>(db, id, clock.GetUtcNow(), cancellationToken)
                : Retry<JobRow>(db, id, clock.GetUtcNow(), cancellationToken)) == 1
                ? Results.NoContent()
                : Results.NotFound());

        demo.MapPost("/old-event", async (OrdersDb db, DemoClock clock, CancellationToken cancellationToken) =>
        {
            var order = OrderId.New();
            await SaveOldEvent(db, order, clock.GetUtcNow(), cancellationToken);
            return new { Order = order };
        });
    }

    /// <summary>
    /// Writes what the release before this one would have left in the outbox. No decision can raise version 1 any more,
    /// so it takes SQL.
    /// </summary>
    public static Task SaveOldEvent(OrdersDb db, OrderId order, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new { OrderId = order, Customer = CustomerId.New(), Total = 10m, At = now });
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO orders.outbox (id, name, event_version, payload, created_at, due_at, attempts)
            VALUES ({Guid.CreateVersion7(now)}, 'orders.order-placed', 1, {payload}, {now}, {now}, 0)
            """, cancellationToken);
    }

    private static IEnumerable<(string Module, ModuleDbContext Db)> Databases(IServiceProvider services) =>
    [
        ("catalog", services.GetRequiredService<CatalogDb>()),
        ("orders", services.GetRequiredService<OrdersDb>()),
        ("billing", services.GetRequiredService<BillingDb>()),
    ];

    private static async Task<Queue> Read<TRow>(string module, string name, ModuleDbContext db, CancellationToken cancellationToken)
        where TRow : QueueRow
    {
        var rows = db.Set<TRow>().AsNoTracking();
        var latest = await rows.OrderByDescending(row => row.DeadAt != null).ThenByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Take(Shown).ToListAsync(cancellationToken);
        return new Queue(
            module,
            name,
            await rows.CountAsync(row => row.DoneAt == null && row.DeadAt == null, cancellationToken),
            await rows.CountAsync(row => row.DoneAt != null, cancellationToken),
            await rows.CountAsync(row => row.DeadAt != null, cancellationToken),
            [.. latest.Select(row => new Work(
                row.Id,
                row.Name,
                row switch { { DeadAt: not null } => "dead", { DoneAt: not null, Failure: not null } => "skipped", { DoneAt: not null } => "done", { Failure: not null } => "retry", _ => "waiting" },
                row.Attempts,
                row.CreatedAt,
                row.DueAt,
                row.Failure,
                row.TraceParent?.Split('-')[1]))]);
    }

    /// <summary>What the documentation says to do with dead work: clear why it was given up, and it is tried again.</summary>
    private static Task<int> Retry<TRow>(ModuleDbContext db, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
        where TRow : QueueRow => db.Set<TRow>().Where(row => row.Id == id && row.DeadAt != null).ExecuteUpdateAsync(
            set => set.SetProperty(row => row.DeadAt, (DateTimeOffset?)null).SetProperty(row => row.Attempts, 0).SetProperty(row => row.DueAt, now),
            cancellationToken);
}
