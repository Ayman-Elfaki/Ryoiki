using Boards;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>A query filter with a scope of its own keeps the rows of others out of every read and every decision.</summary>
public sealed class ScopeTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Queries_and_specifications_only_see_the_scope()
    {
        await using var app = await BoardApp.Start(postgres);
        var (mine, other) = (OfficeId.New(), OfficeId.New());
        await Rent(app, mine, "a");
        await Rent(app, other, "a");

        Assert.Equal(["a0"], await List(app, mine));
        Assert.Equal(["a0"], await List(app, other));
        Assert.Empty(await List(app, OfficeId.New()));
        Assert.Equal(["a0", "a0"], await List(app, null));
    }

    [Fact]
    public async Task Someone_elses_aggregate_cannot_be_loaded()
    {
        await using var app = await BoardApp.Start(postgres);
        var (mine, other) = (OfficeId.New(), OfficeId.New());
        var id = await Rent(app, mine, "a");

        Assert.IsType<Error.NotFound>(await Hand(app, other, id));
        Assert.IsType<Error.NotFound>(await HandByLabel(app, other, "a"));
        Assert.Null(await Hand(app, mine, id));
        Assert.Null(await HandByLabel(app, mine, "a"));
        Assert.Null(await Hand(app, null, id));
        Assert.Equal(["a3"], await List(app, mine));
    }

    /// <summary>Otherwise a row that nobody in the scope can see would be overwritten.</summary>
    [Fact]
    public async Task An_id_that_someone_else_uses_is_a_conflict()
    {
        await using var app = await BoardApp.Start(postgres);
        var (mine, other) = (OfficeId.New(), OfficeId.New());
        var id = await Rent(app, mine, "a");

        var saved = await In(app, other, async services =>
        {
            services.GetRequiredService<IAggregateStore<Locker, LockerId>>().Add(Locker.Rent(id, other, "b"));
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });

        Assert.True(saved.TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.Equal(["a0"], await List(app, mine));
    }

    [Fact]
    public async Task A_job_sees_every_scope()
    {
        await using var app = await BoardApp.Start(postgres);
        await Rent(app, OfficeId.New(), "batch");
        await Rent(app, OfficeId.New(), "batch");

        Assert.IsType<Delivery.Done>(await app.RunJob("hand-keys"));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.locker_keys"));
    }

    [Fact]
    public async Task A_service_can_number_documents_from_a_sequence()
    {
        await using var app = await BoardApp.Start(postgres);
        var office = OfficeId.New();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => In(app, office, services =>
            services.GetRequiredService<RentNext.Handler>().Handle(new(LockerId.New(), office), Token))));

        Assert.Equal(5L, await app.Scalar<long>("SELECT count(DISTINCT label) FROM boards.lockers WHERE label ~ '^L-[1-5]$'"));
    }

    private static async Task<LockerId> Rent(BoardApp app, OfficeId office, string label)
    {
        var id = LockerId.New();
        var saved = await In(app, office, async services =>
        {
            services.GetRequiredService<IAggregateStore<Locker, LockerId>>().Add(Locker.Rent(id, office, label));
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });
        Assert.True(saved.Succeeded);
        return id;
    }

    private static Task<Error?> Hand(BoardApp app, OfficeId? office, LockerId id) => In(app, office, async services =>
        (await services.GetRequiredService<HandKey.Handler>().Handle(new(id, "me"), Token)).TryGetValue(out Error? error) ? error : null);

    private static Task<Error?> HandByLabel(BoardApp app, OfficeId? office, string label) => In(app, office, async services =>
        (await services.GetRequiredService<HandKeyByLabel.Handler>().Handle(new(label, "me"), Token)).TryGetValue(out Error? error) ? error : null);

    private static Task<IReadOnlyList<string>> List(BoardApp app, OfficeId? office, string label = "a") => In(app, office, async services =>
        (await services.GetRequiredService<ListLockers.Handler>().Handle(new(label), Token)).TryGetValue(out IReadOnlyList<string>? found) ? found : []);

    private static Task<T> In<T>(BoardApp app, OfficeId? office, Func<IServiceProvider, Task<T>> work) => app.In(services =>
    {
        services.GetRequiredService<OfficeScope>().Office = office;
        return work(services);
    });
}
