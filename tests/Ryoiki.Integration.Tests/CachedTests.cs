using System.Collections.Concurrent;
using System.Globalization;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

using Store = IAggregateStore<Dish, DishId>;

/// <summary>Responses that stay in memory until what they are made from changes.</summary>
public sealed class CachedTests(Postgres postgres)
{
    private readonly FakeTimeProvider _clock = new(ShopApp.Start);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_same_question_is_answered_from_memory_until_the_time_is_over()
    {
        await using var app = await Start();
        await Offer(app, "Soup");
        await Offer(app, "Stew");

        var first = await List(app, new(Size: 1));
        var again = await List(app, new(Size: 1));
        Assert.Equal((first.Items[0], first.Next, first.Total), (again.Items[0], again.Next, again.Total));
        Assert.Equal((1, "Soup", 2), (Runs(app), again.Items[0].Name, again.Total));

        // Also with a cursor that comes from memory. Every other question is a new one.
        Assert.Equal("Stew", Assert.Single((await List(app, new(Size: 1, Cursor: again.Next))).Items).Name);
        Assert.Equal(["Stew"], await Names(app, "tew"));
        Assert.Equal(["Soup"], await Names(app, "oup"));
        await List(app, new(Least: double.NaN));
        await List(app, new(Least: double.NaN));
        Assert.Equal(5, Runs(app));

        _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await List(app, new(Size: 1));
        Assert.Equal(5, Runs(app));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await List(app, new(Size: 1));
        Assert.Equal(6, Runs(app));
    }

    /// <summary>Whoever has changed something finds it on the next page they open, on the host that did it.</summary>
    [Fact]
    public async Task Every_change_empties_it_at_once()
    {
        await using var app = await Start();
        var id = await Offer(app, "Soup");
        Assert.Equal(["Soup"], await Names(app));
        await Change(app, id, (store, soup) => store.Update(soup.Rename("Hot Soup")));
        Assert.Equal(["Hot Soup"], await Names(app));
        await Offer(app, "Stew");
        Assert.Equal(["Hot Soup", "Stew"], await Names(app));
        await Change(app, id, (store, soup) => store.Remove(soup.Forget()));
        Assert.Equal(["Stew"], await Names(app));
        Assert.Equal(4, Runs(app));

        // Something else has changed. Nothing hangs on that.
        await app.Open("Board");
        Assert.Equal(["Stew"], await Names(app));
        Assert.Equal((4, 4L), (Runs(app), await Told(app)));
    }

    /// <summary>Asked right before and after, so no time passes that could empty it instead.</summary>
    [Fact]
    public async Task What_happens_in_the_background_empties_it_too()
    {
        await using var app = await Start();
        var (soup, stew) = (await Offer(app, "Soup"), await Offer(app, "Stew"));
        var due = _clock.GetUtcNow();
        await app.Enqueue(jobs => NameDish.Enqueue(jobs, new NameDish.Args(soup, "Hot Soup"), due));
        await app.Commit((store, _) => Task.FromResult<object>(
            store.Add(Board.Start(BoardId.New(), "Orders", [Column.Create()]).Then(open => open.Tell(new DishOrdered(stew))))));
        Assert.Equal(["Soup", "Stew"], await Names(app));
        Assert.Equal(1, Runs(app));

        // The job has renamed the one, and the event handler has served the other.
        await app.RunDueWork();
        Assert.Equal(["Hot Soup"], await Names(app));
        Assert.Equal((2, 4L), (Runs(app), await Told(app)));
    }

    [Fact]
    public async Task Two_modules_with_cached_features_share_one_cache()
    {
        await using var app = await Start(replace: services => services.AddCachedResponses());
        await Offer(app, "Soup");
        Assert.Equal(["Soup"], await Names(app));
        Assert.Single(app.Services.GetServices<CachedResponses>());
        Assert.Single(app.Services.GetServices<HostSubscription>(), subscription => subscription.Handler.EventName == "ryoiki.changed");
    }

    [Fact]
    public async Task A_commit_that_fails_changes_nothing_and_tells_nobody()
    {
        await using var app = await Start();
        var id = await Offer(app, "Soup");
        var told = await app.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var soup = (await store.Load<Dish.Offered>(id, Token)).ShouldSucceed();
            await Change(app, id, (other, same) => other.Update(same.Rename("Cold Soup")));
            Assert.Equal(["Cold Soup"], await Names(app));
            var told = await Told(app);
            Assert.True(store.Update(soup.Rename("Hot Soup")).Succeeded);
            Assert.False((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);

            // The next one of the same scope does not tell it either.
            Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            return told;
        });
        Assert.Equal(["Cold Soup"], await Names(app));
        Assert.Equal((1, told), (Runs(app), await Told(app)));
    }

    [Fact]
    public async Task Other_hosts_hear_of_it()
    {
        await using var north = await Start();
        await using var south = await Start(north);
        await Offer(north, "Soup");
        Assert.Equal(["Soup"], await Names(south));

        await Offer(north, "Stew");
        Assert.Equal(["Soup"], await Names(south));
        await south.RunDueWork();
        Assert.Equal(["Soup", "Stew"], await Names(south));
    }

    /// <summary>The commit inside of it comes too early. Whoever asks before the end gets the old answer, which must not stay.</summary>
    [Fact]
    public async Task A_transaction_of_the_caller_counts_when_it_ends()
    {
        await using var app = await Start();
        await app.In(async services =>
        {
            var db = services.GetRequiredService<BoardsDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(Token);
            Assert.True(services.GetRequiredService<Store>().Add(Dish.Offer(DishId.New(), "Soup")).Succeeded);
            Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            Assert.Empty(await Names(app));
            await transaction.CommitAsync(Token);
            return true;
        });
        Assert.Empty(await Names(app));
        await app.RunDueWork();
        Assert.Equal(["Soup"], await Names(app));
    }

    [Fact]
    public async Task A_query_that_a_change_overtakes_is_not_kept()
    {
        await using var app = await Start();
        var kitchen = app.Services.GetRequiredService<Kitchen>();
        var (hasRead, mayGoOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        kitchen.Serve = () =>
        {
            hasRead.SetResult();
            return mayGoOn.Task;
        };
        var slow = Names(app);
        await hasRead.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        kitchen.Serve = () => Task.CompletedTask;
        await Offer(app, "Soup");
        mayGoOn.SetResult();
        Assert.Empty(await slow);
        Assert.Equal(["Soup"], await Names(app));
        Assert.Equal(2, kitchen.Runs);
    }

    [Fact]
    public async Task An_error_is_not_kept_and_a_language_has_its_own_response()
    {
        await using var app = await Start();
        var missing = new LookIntoKitchen.Query(DishId.New());
        Assert.False((await Look(app, missing)).Succeeded);
        Assert.False((await Look(app, missing)).Succeeded);
        Assert.Equal(2, Runs(app));

        var before = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var language in new[] { "de", "ar", "de", "ar" })
            {
                CultureInfo.CurrentUICulture = new Language(language);
                Assert.Equal(language, (await Look(app, new())).ShouldSucceed().Language);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }

        Assert.Equal(4, Runs(app));
    }

    [Fact]
    public async Task Whoever_may_not_ask_gets_nothing_from_memory()
    {
        await using var app = await Start();
        await Names(app);
        app.Services.GetRequiredService<Kitchen>().IsOpen = false;
        var denied = await app.In(services => services.GetRequiredService<ListDishes.Handler>().Handle(new(), Token));
        Assert.True(denied.TryGetValue(out Error? error));
        Assert.IsType<Error.Forbidden>(error);
        Assert.Equal(1, Runs(app));
    }

    /// <summary>A host that hears nothing would keep on giving the old answer.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, false)]
    public async Task A_host_that_does_not_listen_keeps_nothing(bool works, bool? everyHost)
    {
        await using var app = await BoardApp.Start(postgres, clock: _clock, workers: options => (options.Enabled, options.EveryHost) = (works, everyHost));
        await Names(app);
        await Names(app);
        Assert.Equal(2, Runs(app));
    }

    [Fact]
    public async Task What_is_too_large_is_not_kept()
    {
        await using var app = await Start(replace: services => new RyoikiBuilder(services).ConfigureCache(options => options.MaxBytes = 700));
        await Names(app);
        await Names(app);
        Assert.Equal(1, Runs(app));
        await Offer(app, new string('x', 200));
        await Names(app);
        await Names(app);
        Assert.Equal(3, Runs(app));
    }

    [Fact]
    public async Task A_workflow_that_is_deleted_after_its_end_empties_it_too()
    {
        await using var app = await Start();
        await app.In(async services =>
        {
            Assert.True(services.GetRequiredService<IAggregateStore<Shift, ShiftId>>().Add(Shift.Begin(ShiftId.New())).Succeeded);
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });
        Assert.Equal(1, (await Look(app, new())).ShouldSucceed().Shifts);
        _clock.Advance(TimeSpan.FromHours(8));
        await app.RunDueWork();

        var wasDeleted = false;
        for (var hour = 0; hour < 30; hour++)
        {
            // No time passes between the two questions, so only the deletion itself can empty the cache.
            _clock.Advance(TimeSpan.FromHours(1));
            var (before, runs) = (await Shifts(), Runs(app));
            await app.RunDueWork();
            var isDeleted = await app.Scalar<long>("SELECT count(*) FROM boards.shifts") < before;
            Assert.Equal((isDeleted ? 0 : before, isDeleted ? runs + 1 : runs), (await Shifts(), Runs(app)));
            wasDeleted |= isDeleted;
        }

        Assert.True(wasDeleted);

        async Task<int> Shifts() => (await Look(app, new())).ShouldSucceed().Shifts;
    }

    /// <summary>It only concerns the hosts. A transport can lead to other applications, and a test asks for its own events.</summary>
    [Fact]
    public async Task Neither_a_transport_nor_a_test_sees_the_event()
    {
        var transport = new Recorder();
        await using var app = await BoardApp.Start(
            postgres, workers: options => options.Enabled = false, replace: services => services.AddSingleton<IEventTransport>(transport));
        var work = await app.Services.Track(() => Offer(app, "Soup"), cancellationToken: Token);
        Assert.Empty(work.Attempts);
        Assert.Empty(transport.Seen);
        Assert.Equal((1L, 0L), (await Told(app), await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NULL")));
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("state", null)]
    [InlineData("text", null)]
    [InlineData("tenant", "WareRow")]
    [InlineData("captured", "WareRow")]
    [InlineData("time", "WareRow")]
    [InlineData("part", "WarePartsRow")]
    public void What_not_everyone_may_see_cannot_be_kept(string filter, string? refused)
    {
        using var db = new FilteredDb(filter);
        if (refused is null)
        {
            Assert.NotNull(db.Model);
            return;
        }

        var exception = Assert.Throws<InvalidOperationException>(() => db.Model);
        Assert.Contains($"A [Cached] names Ware, but the query filter of {refused} depends on more than the row", exception.Message);
    }

    /// <summary>With real workers and time.</summary>
    [Fact]
    public async Task Hosts_that_run_agree_in_the_end()
    {
        BoardApp[] hosts = [await Run(null), null!, null!];
        try
        {
            (hosts[1], hosts[2]) = (await Run(hosts[0]), await Run(hosts[0]));
            await Task.WhenAll(hosts.Select(host => host.Start()));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var readers = hosts.Select(host => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await Names(host);
                }
            }, Token)).ToList();

            await Parallel.ForEachAsync(Enumerable.Range(0, 60), Token, async (number, _) => await Offer(hosts[number % 3], $"Dish {number}"));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            foreach (var host in hosts)
            {
                while ((await List(host, new())).Total < 60)
                {
                    await Task.Delay(20, limit.Token);
                }
            }

            await stop.CancelAsync();
            await Task.WhenAll(readers);
            await Task.WhenAll(hosts.Select(host => host.Stop()));
            Assert.All(hosts, host => Assert.True(Runs(host) > 0));
        }
        finally
        {
            foreach (var host in hosts.Reverse().Where(host => host is not null))
            {
                await host.DisposeAsync();
            }
        }

        Task<BoardApp> Run(BoardApp? join) => BoardApp.Start(postgres, join: join, workers: options => options.PollInterval = TimeSpan.FromMilliseconds(200));
    }

    private static int Runs(BoardApp app) => app.Services.GetRequiredService<Kitchen>().Runs;

    private static Task<long> Told(BoardApp app) => app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE name = 'ryoiki.changed'");

    private static Task<Page<ListDishes.Item>> List(BoardApp app, ListDishes.Query query) =>
        app.In(async services => (await services.GetRequiredService<ListDishes.Handler>().Handle(query, Token)).ShouldSucceed());

    private static async Task<IReadOnlyList<string>> Names(BoardApp app, string? word = null) => [.. (await List(app, new(word))).Items.Select(dish => dish.Name)];

    private static Task<Result<LookIntoKitchen.Response>> Look(BoardApp app, LookIntoKitchen.Query query) =>
        app.In(services => services.GetRequiredService<LookIntoKitchen.Handler>().Handle(query, Token));

    private static Task<DishId> Offer(BoardApp app, string name) => app.In(async services =>
    {
        var id = DishId.New();
        Assert.True(services.GetRequiredService<Store>().Add(Dish.Offer(id, name)).Succeeded);
        Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
        return id;
    });

    private static Task Change(BoardApp app, DishId id, Action<Store, Dish.Offered> change) => app.In(async services =>
    {
        var store = services.GetRequiredService<Store>();
        change(store, (await store.Load<Dish.Offered>(id, Token)).ShouldSucceed());
        Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
        return true;
    });

    /// <summary>A host that listens, but only when it is told to.</summary>
    private Task<BoardApp> Start(BoardApp? join = null, Action<IServiceCollection>? replace = null) => BoardApp.Start(
        postgres, clock: _clock, join: join, replace: replace, workers: options => (options.EveryHost, options.Jitter) = (true, 0));

    /// <summary>The tests run without the data of real cultures.</summary>
    private sealed class Language(string name) : CultureInfo("")
    {
        public override string Name => name;
    }

#pragma warning disable RYK009 // It needs no module, because nothing but its model is looked at.
    private sealed class FilteredDb(string filter) : ModuleDbContext(
        new DbContextOptionsBuilder().UseNpgsql("Host=nowhere").ReplaceService<IModelCacheKeyFactory, NoModelCache>().Options)
    {
        protected override string Module => "filtered";

        private string? Tenant => filter;

        protected override IReadOnlyList<CachedAggregate> CachedAggregates => [new(typeof(Ware), typeof(WareRow))];

        protected override void ConfigureRows(ModelBuilder builder) => WareRowMapper.Configure(builder);

        protected override void OnRowsConfigured(ModelBuilder builder)
        {
            var captured = filter;
            var ware = builder.Entity<WareRow>();
            _ = filter switch
            {
                "state" => ware.HasQueryFilter(row => row.State != "Gone" && row.Grade != null),
                "text" => ware.HasQueryFilter(row => EF.Functions.ILike(row.State, "%o%")),
                "tenant" => ware.HasQueryFilter(row => Tenant == null || row.State == Tenant),
                "captured" => ware.HasQueryFilter(row => row.State == captured),
                "time" => ware.HasQueryFilter(row => row.CreatedAt < DateTimeOffset.UtcNow),
                _ => ware,
            };
            if (filter == "part")
            {
                builder.Entity<WarePartsRow>().HasQueryFilter(row => row.Position > 0 || Tenant == null);
            }
        }
    }

#pragma warning restore RYK009

    private sealed class NoModelCache : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new();
    }

    private sealed class Recorder : IEventTransport
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            Seen.Enqueue(envelope.Name);
            return Task.FromResult<Delivery>(new Delivery.Done());
        }
    }
}

file static class Results
{
    public static T ShouldSucceed<T>(this Result<T> result) where T : notnull => result.TryGetValue(out T? value) ? value : throw new ArgumentException(result.ToString());
}
