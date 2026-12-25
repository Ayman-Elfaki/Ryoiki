using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Benchmarks;

/// <summary>
/// How fast the workers get through events that are waiting, and what they ask the database for. BenchmarkDotNet is made for short
/// operations that can be repeated, which this is not.
/// </summary>
internal static class Queues
{
    private sealed record Scenario(string Name, int Events, int Keys, int Parallelism, int History, int Backlog = 0);

    private static readonly Scenario[] Scenarios =
    [
        new("plain, one at a time", 1000, 0, 1, 0),
        new("plain, 8 at once", 1000, 0, 8, 0),
        new("keyed, one at a time", 500, 100, 1, 0),
        new("keyed, 8 at once", 500, 100, 8, 0),
        new("plain, 100k finished", 1000, 0, 1, 100_000),
        new("keyed, 8 at once, 100k finished, 100 keys", 500, 100, 8, 100_000),
        new("keyed, 8 at once, 100k finished, 1 key", 200, 1, 8, 100_000),
        new("plain, 100k waiting", 1000, 0, 1, 0, 100_000),
        new("keyed, 8 at once, 20k waiting", 200, 1000, 8, 0, 20_000),
    ];

    public static async Task Run(string[] only)
    {
        Console.WriteLine($"{"Scenario",-46}{"Events",8}{"Events/s",10}{"SQL/event",11}");
        foreach (var scenario in Scenarios.Where(scenario => only is [] || only.Any(scenario.Name.Contains)))
        {
            await Drain(scenario);
        }

        if (only is [] || only.Contains("commit"))
        {
            await Commits();
        }
    }

    private static async Task Drain(Scenario scenario)
    {
        await using var host = await BenchHost.Create(workers: options =>
        {
            options.Enabled = true;
            options.Events(events => events.Parallelism = scenario.Parallelism);
        });
        await Insert(host, scenario.History, scenario.Keys, isDone: true);
        await Insert(host, scenario.Events + scenario.Backlog, scenario.Keys, isDone: false);
        await host.Execute("VACUUM ANALYZE bench.outbox");

        // The first ones pay for compiling the queries.
        await host.StartWorkers();
        const int warmup = 50;
        await Handled(host, warmup);
        var (sql, before, watch) = (host.Sql.Count, await Done(host), Stopwatch.StartNew());
        var target = Math.Min(before + scenario.Events - 100, scenario.Events + scenario.Backlog);
        while (await Done(host) < target && watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            await Task.Delay(20);
        }

        var (seconds, commands, events) = (watch.Elapsed.TotalSeconds, host.Sql.Count - sql, await Done(host) - before);
        await host.StopWorkers();
        Console.WriteLine($"{scenario.Name,-46}{events,8}{events / seconds,10:F0}{(double)commands / Math.Max(events, 1),11:F1}");
    }

    /// <summary>What the workers do because a request has saved something that is not for them.</summary>
    private static async Task Commits()
    {
        const int commits = 200;
        foreach (var isEnabled in new[] { false, true })
        {
            await using var host = await BenchHost.Create(workers: options => (options.Enabled, options.PollInterval) = (isEnabled, TimeSpan.FromMinutes(1)));
            var id = await Host(host);
            await host.StartWorkers();
            await Task.Delay(1000);
            var sql = host.Sql.Count;
            for (var i = 0; i < commits; i++)
            {
                await host.In(services => services.GetRequiredService<Increase.Handler>().Handle(new(id)));
                await Task.Delay(10);
            }

            await Task.Delay(200);
            Console.WriteLine($"{$"commit without events, workers {(isEnabled ? "on" : "off")}",-46}{commits,8}{"",10}{(double)(host.Sql.Count - sql) / commits,11:F1}");
            await host.StopWorkers();
        }

        static Task<BasketId> Host(BenchHost host) => host.In(async services =>
        {
            var id = BasketId.New();
            services.GetRequiredService<IAggregateStore<Basket, BasketId>>().Add(Basket.Start(id, Specifications.Parse("one"), [], []));
            await services.GetRequiredKeyedService<IUnitOfWork>("bench").Commit(default);
            return id;
        });
    }

    private static async Task Handled(BenchHost host, int count)
    {
        while (await Done(host) < count)
        {
            await Task.Delay(20);
        }
    }

    /// <summary>Not counted by looking at what is finished, because with a long history that would be a load of its own.</summary>
    private static Task<long> Done(BenchHost host) => Task.FromResult((long)Volatile.Read(ref Handlers.Count) - host.Offset);

    /// <summary>Written directly, because raising 100,000 events would take longer than measuring them.</summary>
    private static async Task Insert(BenchHost host, int count, int keys, bool isDone)
    {
        host.Offset = Volatile.Read(ref Handlers.Count);
        if (count == 0)
        {
            return;
        }

        var (name, payload, key) = keys == 0
            ? ("bench.plain", "'{\"Number\":' || n || '}'", "NULL")
            : ("bench.keyed", $"'{{\"Thing\":' || (n % {keys}) || ',\"Number\":' || n || '}}'", $"(n % {keys})::text");
        await host.Execute($"""
            INSERT INTO bench.outbox (id, name, event_version, payload, created_at, due_at, attempts, key, done_at)
            SELECT gen_random_uuid(), '{name}', 1, {payload}, at, at, {(isDone ? 1 : 0)}, {key}, {(isDone ? "at" : "NULL")}
            FROM (SELECT n, now() - interval '{(isDone ? 20 : 10)} days' + n * interval '1 second' AS at FROM generate_series(1, {count}) AS n) AS numbers
            """);
    }
}

internal static class Handlers
{
    /// <summary>How many events were handled in this process.</summary>
    public static int Count;
}
