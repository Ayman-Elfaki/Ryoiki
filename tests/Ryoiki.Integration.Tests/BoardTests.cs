using System.Text.Json;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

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

    /// <summary>It would be the first again in the next run, so nothing behind it would ever get its turn.</summary>
    [Fact]
    public async Task A_decision_that_the_database_refuses_does_not_hold_back_the_others()
    {
        await using var app = await BoardApp.Start(postgres, new BatchPlan((boards, jobs) =>
        {
            Remind.Enqueue(jobs, new Remind.Args("the next batch"), DateTimeOffset.UtcNow);
            return boards.Select(board => board.Add(board.Columns[0].Cards[0].Text + "!"));
        }));
        var bad = await app.Open("batch", Column.Create(Card.Create("bad")));
        var good = await app.Open("batch", Column.Create(Card.Create("good")));
        await app.Scalar<object>("ALTER TABLE boards.board_columns_cards ADD CHECK (text <> 'bad!')");

        Assert.IsType<Delivery.Done>(await app.RunJob("batch"));
        Assert.Equal(["bad"], await app.Cards(bad));
        Assert.Equal(["good", "good!"], await app.Cards(good));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE name = 'remind'"));
    }

    /// <summary>Skipping everything would look like success. The job has to be tried again.</summary>
    [Fact]
    public async Task A_database_that_does_not_work_fails_the_whole_batch()
    {
        await using var app = await BoardApp.Start(postgres, new BatchPlan((boards, _) => boards.Select(board => board.Add("card"))));
        await app.Open("batch");
        await app.Scalar<object>("ALTER TABLE boards.board_columns_cards RENAME COLUMN text TO words");
        await Assert.ThrowsAnyAsync<Exception>(() => app.RunJob("batch"));

        await app.Scalar<object>("ALTER TABLE boards.board_columns_cards RENAME COLUMN words TO text");
        await app.Scalar<object>("CREATE FUNCTION boards.fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'full' USING ERRCODE = '53100'; END $$");
        await app.Scalar<object>("CREATE TRIGGER fail BEFORE INSERT ON boards.board_columns_cards FOR EACH ROW EXECUTE FUNCTION boards.fail()");
        await Assert.ThrowsAsync<DbUpdateException>(() => app.RunJob("batch"));
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_back_fails_the_whole_list()
    {
        await using var app = await BoardApp.Start(postgres);
        Task<IReadOnlyList<Memo.Written>> All() => app.In(services =>
            services.GetRequiredService<IAggregateStore<Memo, MemoId>>().List(new Saying("this"), 10, Token));

        await app.In(async services =>
        {
            for (var i = 0; i < 2; i++)
            {
                Assert.True(Moment.Parse(DateTimeOffset.UnixEpoch).TryGetValue(out Moment? at));
                Assert.True(services.GetRequiredService<IAggregateStore<Memo, MemoId>>()
                    .Add(Memo.Write(MemoId.New(), at, new Detail($"{i}", Mood.Calm), "this")).Succeeded);
            }

            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });
        Assert.Equal(2, (await All()).Count);

        await app.Scalar<object>("UPDATE boards.memos SET detail = '{}' WHERE detail LIKE '%\"0\"%'");
        await Assert.ThrowsAsync<CorruptStateException>(All);
    }

    [Fact]
    public async Task A_workflow_that_stays_in_its_state_does_not_start_to_wait_again()
    {
        await using var app = await BoardApp.Start(postgres);
        var set = new TimerSet(TimerId.New());
        for (var i = 0; i < 2; i++)
        {
            await app.In(async services =>
            {
                var store = services.GetRequiredService<IWorkflowStore<Boards.Timer, TimerId>>();
                Assert.True((await store.Find(set.TimerId, Token) is Boards.Timer.Running running
                    ? store.Update(running.Again(set))
                    : store.Add(Boards.Timer.Begin(set))).Succeeded);
                return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
            });
        }

        Assert.Equal(2, await app.Scalar<int>("SELECT times FROM boards.timers"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs"));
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

    /// <summary>Each word is a card and each part between bars a column. A number is the column as it was, with other cards.</summary>
    [Theory]
    [InlineData("a b | c", "1: a | 2: c b")]
    [InlineData("a b | c", "1: a c b | 2:")]
    [InlineData("a b | c", "1: c | 2: b a")]
    [InlineData("a b | c", "2: a | 1: c b")]
    [InlineData("a b | c", "2: c a b")]
    [InlineData("a b | c", "1: a b c")]
    [InlineData("a b | c", "new: b c | 1: a | 2:")]
    [InlineData("a b | c", "new: b | new: c a")]
    [InlineData("a b | c", "1: a+ | 2: b+ c")]
    [InlineData("a b | c", "2: b")]
    public async Task Cards_can_move_between_columns(string before, string after)
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await app.Open("board", [.. before.Split(" | ").Select(cards => Column.Create([.. cards.Split(' ').Select(Card.Create)]))]);
        Board.Open expected = null!;
        var saved = await app.Commit(async (store, _) =>
        {
            var board = await Load(store, id);
            var decision = board.Arrange([.. after.Split(" | ").Select(column => Arranged(board, column))]);
            expected = decision.ShouldBeAccepted();
            return store.Update(decision);
        });

        Assert.True(saved.Succeeded);
        expected.ShouldHaveSameContentAs(await app.Read(id));
        Assert.Equal((long)expected.Columns.Sum(column => column.Cards.Count), await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
        Assert.Equal((long)expected.Columns.Count, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns"));
    }

    private static Column Arranged(Board.Open board, string text)
    {
        var (name, words) = text.Split(':') is [var first, var rest] ? (first, rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)) : throw new ArgumentException(text);
        var cards = words.Select(word => board.Columns.SelectMany(column => column.Cards).Single(card => card.Text == word.TrimEnd('+')) is var card
            && word.EndsWith('+') ? card.Say(word) : card).ToArray();
        return name == "new" ? Column.Create(cards) : board.Columns[int.Parse(name) - 1].Holding(cards);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Cards_and_columns_can_move_between_boards(bool sourceFirst, bool wholeColumn)
    {
        await using var app = await BoardApp.Start(postgres);
        var from = await app.Open("from", Column.Create(Card.Create("a"), Card.Create("b")), Column.Create());
        var to = await app.Open("to", Column.Create(Card.Create("c")));
        var saved = await app.Commit(async (store, _) =>
        {
            var (source, target) = (await Load(store, from), await Load(store, to));
            var (first, moved) = (source.Columns[0], source.Columns[0].Cards[1].Say("b+"));
            Decision<Board.Open>[] decisions = wholeColumn
                ? [source.Arrange(source.Columns[1]), target.Arrange(target.Columns[0], first)]
                : [source.Arrange(first.Holding(first.Cards[0]), source.Columns[1]), target.Arrange(target.Columns[0].With(moved))];
            Assert.All(sourceFirst ? decisions : decisions.Reverse(), decision => Assert.True(store.Update(decision).Succeeded));
            return true;
        });

        Assert.True(saved.Succeeded);
        Assert.Equal(wholeColumn ? [] : ["a"], await app.Cards(from));
        Assert.Equal(wholeColumn ? ["c", "a", "b"] : ["c", "b+"], await app.Cards(to));
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task What_moves_out_of_a_board_stays_when_the_board_is_removed(bool removedFirst, bool wholeColumn)
    {
        await using var app = await BoardApp.Start(postgres);
        var from = await app.Open("from", Column.Create(Card.Create("a"), Card.Create("b")));
        var to = await app.Open("to", Column.Create(Card.Create("c")));
        var saved = await app.Commit(async (store, _) =>
        {
            var (source, target) = (await Load(store, from), await Load(store, to));
            var column = source.Columns[0];
            var arranged = wholeColumn ? target.Arrange(target.Columns[0], column) : target.Arrange(target.Columns[0].With(column.Cards[1]));
            Action[] steps = [() => Assert.True(store.Remove(source.Remove()).Succeeded), () => Assert.True(store.Update(arranged).Succeeded)];
            Array.ForEach(removedFirst ? steps : [.. steps.Reverse()], step => step());
            return true;
        });

        Assert.True(saved.Succeeded);
        Assert.Equal(wholeColumn ? ["c", "a", "b"] : ["c", "b"], await app.Cards(to));
        Assert.Equal(wholeColumn ? 3L : 2L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.boards"));
    }

    /// <summary>EF Core does not know the first one yet when the second decision comes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_card_cannot_be_in_two_places(bool isNewBoard)
    {
        await using var app = await BoardApp.Start(postgres);
        BoardId[] ids = [await app.Open("one", Column.Create()), await app.Open("two", Column.Create())];
        var card = Card.Create("new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Commit(async (store, _) =>
        {
            var (first, second) = (await Load(store, ids[0]), await Load(store, ids[1]));
            Assert.True((isNewBoard
                ? store.Add(Board.Start(BoardId.New(), "three", Column.Create(card)))
                : store.Update(first.Arrange(first.Columns[0].With(card)))).Succeeded);
            return store.Update(second.Arrange(second.Columns[0].With(card)));
        }));

        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.boards"));
    }

    [Fact]
    public async Task A_list_of_values_is_saved_when_it_changes_and_only_then()
    {
        var sql = new Statements();
        await using var app = await BoardApp.Start(postgres, options: options => options.AddInterceptors(sql));
        var id = TrayId.New();
        await Save(store => Task.FromResult(store.Add(Tray.Fill(id, "cup"))));

        sql.Clear();
        await Save(async store => store.Update((await Filled(store)).Copy()));
        Assert.Contains("moves", Assert.Single(sql.Updates));
        Assert.DoesNotContain("things", Assert.Single(sql.Updates));

        await Save(async store => store.Update((await Filled(store)).Put("spoon")));
        Assert.Equal("""["cup","spoon"]""", await app.Scalar<string>("SELECT things FROM boards.trays"));

        Task Save(Func<IAggregateStore<Tray, TrayId>, Task<Result<Tray.Filled>>> work) => app.In(async services =>
        {
            Assert.True((await work(services.GetRequiredService<IAggregateStore<Tray, TrayId>>())).Succeeded);
            Assert.True((await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).Succeeded);
            return true;
        });

        async Task<Tray.Filled> Filled(IAggregateStore<Tray, TrayId> store) => Assert.IsType<Tray.Filled>(await store.Find(id, Token));
    }

    /// <summary>A copy that keeps the ID would silently take the card away from where it was.</summary>
    [Theory]
    [InlineData("within")]
    [InlineData("unsaved")]
    [InlineData("source first")]
    [InlineData("target first")]
    public async Task A_card_cannot_be_in_two_places(string kind)
    {
        await using var app = await BoardApp.Start(postgres);
        var from = await app.Open("from", Column.Create(Card.Create("a")), Column.Create());
        var to = await app.Open("to", Column.Create());
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Commit(async (store, _) =>
        {
            var (source, target) = (await Load(store, from), await Load(store, to));
            var card = source.Columns[0].Cards[0];
            var copy = target.Arrange(target.Columns[0].With(card));
            Decision<Board.Open>[] decisions = kind switch
            {
                "within" => [source.Arrange(source.Columns[0], source.Columns[1].With(card))],
                "unsaved" => [copy],
                "source first" => [source.Arrange(source.Columns[0], source.Columns[1]), copy],
                _ => [copy, source.Arrange(source.Columns[0], source.Columns[1])],
            };
            Array.ForEach(decisions, decision => store.Update(decision));
            return true;
        }));

        Assert.Equal(["a"], await app.Cards(from));
        Assert.Empty(await app.Cards(to));
    }

    [Fact]
    public async Task A_removed_card_stays_when_the_change_is_discarded()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await app.Open("board", Column.Create(Card.Create("a")));
        var saved = await app.Commit(async (store, services) =>
        {
            var board = await Load(store, id);
            store.Update(board.Arrange(board.Columns[0].Holding()));
            services.GetRequiredKeyedService<IUnitOfWork>("boards").Discard();
            return store.Add(Board.Start(BoardId.New(), "other"));
        });

        Assert.True(saved.Succeeded);
        Assert.Equal(["a"], await app.Cards(id));
    }

    [Fact]
    public async Task A_removed_board_stays_when_the_change_is_discarded()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await app.Open("board", Column.Create(Card.Create("a")));
        await app.In(async services =>
        {
            var store = services.GetRequiredService<Store>();
            var unitOfWork = services.GetRequiredKeyedService<IUnitOfWork>("boards");
            Assert.True(store.Remove((await Load(store, id)).Remove()).Succeeded);
            unitOfWork.Discard();

            // The same scope can load it again and work on.
            Assert.True(store.Update((await Load(store, id)).Add("b")).Succeeded);
            return await unitOfWork.Commit(Token);
        });
        Assert.Equal(["a", "b"], await app.Cards(id));
    }

    private static async Task<Board.Open> Load(Store store, BoardId id) => Assert.IsType<Board.Open>(await store.Find(id, Token));
}

/// <summary>The test module alone, with its workers driven by hand.</summary>
internal sealed class BoardApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    /// <summary>Beside the connections of the app, so that looking at the database does not disturb them.</summary>
    private readonly NpgsqlDataSource _source;

    private BoardApp(string connection, ServiceProvider services) => (Connection, _services, _source) = (connection, services, NpgsqlDataSource.Create(connection));

    public string Connection { get; }

    public IServiceProvider Services => _services;

    public IOperations Operations => _services.GetRequiredKeyedService<IOperations>("boards");

    /// <param name="join">Another host, whose database this one shares.</param>
    public static async Task<BoardApp> Start(
        Postgres postgres, BatchPlan? plan = null, Action<DbContextOptionsBuilder>? options = null,
        Action<NpgsqlDbContextOptionsBuilder>? database = null, HoldPlan? hold = null, Action<WorkerOptions>? workers = null,
        TimeProvider? clock = null, Action<IServiceCollection>? replace = null, PingPlan? ping = null, MovePlan? move = null, CollectPlan? collect = null,
        WatchPlan? watch = null, RegionPlan? region = null, BoardApp? join = null,
        InvitationPlan? invitation = null)
    {
        var connection = join?.Connection ?? await postgres.CreateDatabase();
        var services = new ServiceCollection().AddLogging().AddSingleton(plan ?? new BatchPlan((_, _) => []))
            .AddSingleton(ping ?? new PingPlan((_, _) => Result.Ok))
            .AddSingleton(move ?? new MovePlan((_, _, _) => Task.FromResult(Result.Ok)))
            .AddSingleton(collect ?? new CollectPlan((_, _) => Task.FromResult(Result.Ok)))
            .AddSingleton(watch ?? new WatchPlan())
            .AddSingleton(region ?? new RegionPlan())
            .AddSingleton(invitation ?? new InvitationPlan((_, _) => Task.FromResult(Result.Ok)))
            .AddSingleton(hold ?? new HoldPlan((_, _) => Task.CompletedTask)).AddSingleton(clock ?? TimeProvider.System);
        BoardsModule.ConfigureServices(services);
        new RyoikiBuilder(services).UseDatabase((builder, _) =>
        {
            builder.UseNpgsql(connection, database);
            options?.Invoke(builder);
        }).ConfigureWorkers(options =>
        {
            options.Enabled = false;
            workers?.Invoke(options);
        });
        replace?.Invoke(services);
        var app = new BoardApp(connection, services.BuildServiceProvider());
        if (join is not null)
        {
            return app;
        }

        await app.In(async provider =>
        {
            await provider.GetRequiredService<BoardsDb>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            return true;
        });
        return app;
    }

    /// <summary>Everything that is due, by hand.</summary>
    public Task<int> RunDueWork() => _services.RunDueWork(TestContext.Current.CancellationToken);

    /// <summary>Starts the workers, as a host does.</summary>
    public async Task Start()
    {
        foreach (var worker in _services.GetServices<IHostedService>())
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
        }
    }

    public Task Stop() => Task.WhenAll(_services.GetServices<IHostedService>().Select(worker => worker.StopAsync(CancellationToken.None)));

    public Task Enqueue(Action<IJobScheduler> enqueue) => In(async services =>
    {
        enqueue(services.GetRequiredKeyedService<IJobScheduler>("boards"));
        return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(TestContext.Current.CancellationToken);
    });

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

    public Task<Delivery> RunJob(string name, object? args = null) => In(services => services.GetServices<JobDefinition>()
        .Single(job => job.Name == name).Run(
            services, args is null ? null : JsonSerializer.Serialize(args, StoredJson.Options), TestContext.Current.CancellationToken));

    public async Task<T> Scalar<T>(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        return await command.ExecuteScalarAsync() is T value ? value : default!;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _source.DisposeAsync();
        Postgres.Release(Connection);
    }
}
