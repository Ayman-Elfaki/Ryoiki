using Microsoft.EntityFrameworkCore;
using Restaurant.Floor;
using Restaurant.Guests;
using Restaurant.Reservations;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Host.Demo;

/// <summary>
/// What the operations page needs. Only mapped in development, because it shows and changes everything without asking
/// who is there.
/// </summary>
public static class DemoEndpoints
{
    private const int Shown = 25;

    public sealed record Clock(DateTimeOffset Now, TimeSpan Ahead);

    /// <param name="Until">Either this or <paramref name="Minutes"/>. A time that is over changes nothing.</param>
    public sealed record Advance(double? Minutes, DateTimeOffset? Until);

    public sealed record Queue(string Module, string Name, int Waiting, int Done, int Dead, IReadOnlyList<Work> Latest);

    public sealed record Work(Guid Id, string Name, string State, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset DueAt, string? Failure);

    public static void MapDemo(this IEndpointRouteBuilder endpoints)
    {
        var demo = endpoints.MapGroup("/demo").WithTags("demo");

        demo.MapGet("/clock", (DemoClock clock) => new Clock(clock.GetUtcNow(), clock.Ahead));
        demo.MapPost("/clock", (Advance advance, DemoClock clock) =>
        {
            var by = advance.Until - clock.GetUtcNow() ?? TimeSpan.FromMinutes(Math.Clamp(advance.Minutes ?? 0, 0, 60 * 24 * 366));
            if (by > TimeSpan.FromDays(366))
            {
                return Results.BadRequest();
            }

            clock.Advance(by > TimeSpan.Zero ? by : TimeSpan.Zero);
            return Results.Ok(new Clock(clock.GetUtcNow(), clock.Ahead));
        });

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
    }

    private static IEnumerable<(string Module, ModuleDbContext Db)> Databases(IServiceProvider services) =>
    [
        ("reservations", services.GetRequiredService<ReservationsDb>()),
        ("guests", services.GetRequiredService<GuestsDb>()),
        ("floor", services.GetRequiredService<FloorDb>()),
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
                row.Failure))]);
    }
}
