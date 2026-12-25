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

    protected async Task Start(bool retries = false) => Host = await BenchHost.Create(retries: retries);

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

/// <summary>The same with children, so that most of what is loaded is not the aggregates themselves.</summary>
public class SaveManyWithChildren : PersistenceBase
{
    [GlobalSetup]
    public async Task Setup()
    {
        await Start();
        await Add(Host, "many", items: 50, notes: 3, count: 100);
    }

    [Benchmark]
    public Task<bool> Change_100() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<IncreaseAll.Handler>().Handle(new(Specifications.Parse("many")))).AsPlain());
        return true;
    });
}

/// <summary>With <c>EnableRetryOnFailure</c>, a commit has to find out later whether it was applied.</summary>
public class SaveWithRetries : PersistenceBase
{
    private BasketId _id;

    [GlobalSetup]
    public async Task Setup()
    {
        await Start(retries: true);
        _id = await Add(Host, "one", items: 200, notes: 20);
        await Add(Host, "many", items: 3, notes: 3, count: 100);
    }

    [Benchmark]
    public Task<bool> One() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<Increase.Handler>().Handle(new(_id))).AsPlain());
        return true;
    });

    [Benchmark]
    public Task<bool> Many() => Host.In(async services =>
    {
        Check((await services.GetRequiredService<IncreaseAll.Handler>().Handle(new(Specifications.Parse("many")))).AsPlain());
        return true;
    });
}

/// <summary>A workflow that has a timeout but no deadline, and an aggregate that takes several queries.</summary>
public class SaveOthers : PersistenceBase
{
    private ParcelId _parcel;
    private CrewId _crew;

    [GlobalSetup]
    public async Task Setup()
    {
        await Start();
        (_parcel, _crew) = (ParcelId.New(), CrewId.New());
        await Host.In(async services =>
        {
            services.GetRequiredService<IWorkflowStore<Parcel, ParcelId>>().Add(Parcel.Send(new(_parcel)));
            services.GetRequiredService<IAggregateStore<Crew, CrewId>>().Add(Crew.Form(_crew, Items(20), Items(20)));
            Check(await services.GetRequiredKeyedService<IUnitOfWork>("bench").Commit(default));
            return true;
        });

        static EntityList<Item> Items(int count)
        {
            Amount.Parse(3).TryGetValue(out Amount? amount);
            return [.. Enumerable.Range(0, count).Select(number => Item.Create(Specifications.Parse($"Item {number}"), amount!))];
        }
    }

    [Benchmark]
    public Task<bool> Workflow() => Host.In(async services =>
    {
        var store = services.GetRequiredService<IWorkflowStore<Parcel, ParcelId>>();
        store.Update(((Parcel.Moving)(await store.Find(_parcel, default))!).Move(new(_parcel)));
        Check(await services.GetRequiredKeyedService<IUnitOfWork>("bench").Commit(default));
        return true;
    });

    [Benchmark]
    public Task<Crew?> Load_two_lists() => Host.In(services =>
        services.GetRequiredService<IAggregateStore<Crew, CrewId>>().Find(_crew, default));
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
