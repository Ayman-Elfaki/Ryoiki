using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Benchmarks;

/// <summary>Whole features against a real database.</summary>
public abstract class PersistenceBase
{
    private protected BenchHost Host { get; private set; } = null!;

    private protected static async Task<BasketId> Add(BenchHost host, string label, int items, int notes, int count = 1)
    {
        var id = BasketId.New();
        await host.In(async services =>
        {
            var store = services.GetRequiredService<IAggregateStore<Basket, BasketId>>();
            for (var i = 0; i < count; i++)
            {
                id = BasketId.New();
                Amount.Parse(3).TryGetValue(out Amount? amount);
                store.Add(Basket.Start(
                    id, Specifications.Parse(label),
                    [.. Enumerable.Range(0, items).Select(number => Item.Create(Specifications.Parse($"Item {number}"), amount!))],
                    [.. Enumerable.Range(0, notes).Select(number => new Note($"Note {number}", number))]));
            }

            Check(await services.GetRequiredKeyedService<IUnitOfWork>("bench").Commit(default));
            return true;
        });
        return id;
    }

    private protected static void Check(Result result)
    {
        if (result.TryGetValue(out Error? error))
        {
            throw new InvalidOperationException($"{error}");
        }
    }

    protected async Task Start() => Host = await BenchHost.Create();

    [GlobalCleanup]
    public async Task Cleanup() => await Host.DisposeAsync();
}

/// <summary>Load, decide, save and commit one aggregate.</summary>
public class SaveOne : PersistenceBase
{
    private BasketId _id;

    [Params(1, 20, 200)]
    public int Children { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        await Start();
        _id = await Add(Host, "one", Children, notes: 20);
    }

    [Benchmark]
    public Task<bool> Change() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<Increase.Handler>().Handle(new(_id))).AsPlain());
        return true;
    });

    [Benchmark]
    public Task<bool> Change_with_event() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<Announce.Handler>().Handle(new(_id))).AsPlain());
        return true;
    });
}

/// <summary>A handler that returns a list of decisions, which commits each of them.</summary>
public class SaveMany : PersistenceBase
{
    [Params(10, 100, 500)]
    public int Decisions { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        await Start();
        await Add(Host, "many", items: 3, notes: 3, count: Decisions);
    }

    [Benchmark]
    public Task<bool> Change_all() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<IncreaseAll.Handler>().Handle(new(Specifications.Parse("many")))).AsPlain());
        return true;
    });
}

/// <summary>A page of a list.</summary>
public class Pages : PersistenceBase
{
    private Cursor? _next;

    [GlobalSetup]
    public async Task Setup()
    {
        await Start();
        await Add(Host, "pages", items: 0, notes: 0, count: 200);
        _next = (await First()).Next;
    }

    [Benchmark]
    public Task<Page<ListBaskets.Line>> First() => Read(null);

    [Benchmark]
    public Task<Page<ListBaskets.Line>> Second() => Read(_next);

    private Task<Page<ListBaskets.Line>> Read(Cursor? cursor) => Host.In(async services =>
        (await services.GetRequiredService<ListBaskets.Handler>().Handle(new(cursor, 20))).TryGetValue(out Page<ListBaskets.Line>? page)
            ? page
            : throw new InvalidOperationException("No page."));
}

internal static class ResultExtensions
{
    public static Result AsPlain<T>(this Result<T> result) where T : notnull => result.TryGetValue(out Error? error) ? error : Result.Ok;
}
