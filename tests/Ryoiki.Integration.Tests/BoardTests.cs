using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

using Store = IAggregateStore<Board, BoardId>;

/// <summary>What the sample does not do, tried with a module of its own.</summary>
public sealed class BoardTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_the_first_decision_of_a_list_about_the_same_aggregate_is_saved()
    {
        await using var app = await BoardApp.Start(postgres, new BatchPlan((boards, _) => [boards[0].Add("first"), boards[0].Add("second")]));
        var id = await app.Open("batch");

        await app.RunJob("batch");
        Assert.Equal(["first"], await app.Cards(id));
    }

    [Fact]
    public async Task A_feature_called_by_another_does_not_lose_its_change()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await app.Open("board");

        var result = await app.In(services =>
            services.GetRequiredService<AddTwoCards.Handler>().Handle(new(id, "inner", "outer"), Token));

        Assert.True(result.TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.Equal(["inner"], await app.Cards(id));
    }

    [Fact]
    public async Task A_feature_called_before_a_list_of_decisions_does_not_lose_its_change()
    {
        await using var app = await BoardApp.Start(postgres);
        BoardId[] ids = [await app.Open("all"), await app.Open("all")];

        var result = await app.In(services =>
            services.GetRequiredService<AddTwoCardsToAll.Handler>().Handle(new("all", "inner", "outer"), Token));

        Assert.True(result.Succeeded);
        var cards = await Task.WhenAll(app.Cards(ids[0]), app.Cards(ids[1]));
        Assert.Equal(["inner", "outer"], cards.SelectMany(texts => texts).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Jobs_queued_next_to_a_list_of_decisions_survive_a_conflict(bool changed)
    {
        string? connection = null;
        await using var app = await BoardApp.Start(postgres, new BatchPlan((boards, jobs) =>
        {
            Remind.Enqueue(jobs, new Remind.Args("the next batch"), DateTimeOffset.UtcNow);
            if (changed)
            {
                using var source = NpgsqlDataSource.Create(connection!);
                using var command = source.CreateCommand($"UPDATE boards.boards SET version = version + 1 WHERE id = '{boards[0].Id.Value}'");
                command.ExecuteNonQuery();
            }

            return boards.Select(board => board.Add("card"));
        }));
        connection = app.Connection;
        BoardId[] ids = [await app.Open("batch"), await app.Open("batch")];

        await app.RunJob("batch");
        var cards = await Task.WhenAll(app.Cards(ids[0]), app.Cards(ids[1]));
        Assert.Equal(changed ? 1 : 2, cards.Sum(texts => texts.Count));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'remind'"));
    }

    [Fact]
    public async Task What_a_feature_queued_before_it_threw_is_not_saved_by_the_next_one()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await app.Open("board");
        await app.In(async services =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<QueueAndFail.Handler>().Handle(cancellationToken: Token));
            return await services.GetRequiredService<AddCard.Handler>().Handle(new(id, "card"), Token);
        });

        Assert.Equal(["card"], await app.Cards(id));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs"));
    }
}

/// <summary>The test module alone, with its workers driven by hand.</summary>
internal sealed class BoardApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private BoardApp(string connection, ServiceProvider services) => (Connection, _services) = (connection, services);

    public string Connection { get; }

    public static async Task<BoardApp> Start(Postgres postgres, BatchPlan? plan = null)
    {
        var connection = await postgres.CreateDatabase();
        var services = new ServiceCollection().AddLogging().AddSingleton(plan ?? new BatchPlan((_, _) => []));
        BoardsModule.ConfigureServices(services);
        new RyoikiBuilder(services).UseDatabase((options, _) => options.UseNpgsql(connection)).ConfigureWorkers(options => options.Enabled = false);
        var app = new BoardApp(connection, services.BuildServiceProvider());
        await app.In(async provider =>
        {
            await provider.GetRequiredService<BoardsDb>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            return true;
        });
        return app;
    }

    public async Task<T> In<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Saves a board and returns its ID.</summary>
    public async Task<BoardId> Open(string title, params Column[] columns)
    {
        var id = BoardId.New();
        await Commit((store, _) => Task.FromResult<object>(store.Add(Board.Start(id, title, columns is [] ? [Column.Create()] : columns))));
        return id;
    }

    public Task<Result> Commit(Func<Store, IServiceProvider, Task<object>> work) => In(async services =>
    {
        await work(services.GetRequiredService<Store>(), services);
        return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(TestContext.Current.CancellationToken);
    });

    public Task<Board.Open> Read(BoardId id) => In(async services =>
        Assert.IsType<Board.Open>(await services.GetRequiredService<Store>().Find(id, TestContext.Current.CancellationToken)));

    public async Task<IReadOnlyList<string>> Cards(BoardId id) =>
        [.. (await Read(id)).Columns.SelectMany(column => column.Cards).Select(card => card.Text)];

    public Task<Delivery> RunJob(string name) => In(services => services.GetServices<JobDefinition>()
        .Single(job => job.Name == name).Run(services, null, TestContext.Current.CancellationToken));

    public async Task<T> Scalar<T>(string sql)
    {
        await using var source = NpgsqlDataSource.Create(Connection);
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync() is T value ? value : default!;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Postgres.Release(Connection);
    }
}
