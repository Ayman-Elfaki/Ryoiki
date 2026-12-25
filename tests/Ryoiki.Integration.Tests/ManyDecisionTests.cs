using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

using Store = IAggregateStore<Board, BoardId>;

/// <summary>With many aggregates loaded and few of them changed, EF Core is only told to look at those.</summary>
public sealed class ManyDecisionTests(Postgres postgres)
{
    private const int Count = 30;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_decision_of_a_long_list_is_saved_except_the_one_that_conflicts(bool retries)
    {
        await using var app = await BoardApp.Start(postgres, database: retries ? npgsql => npgsql.EnableRetryOnFailure() : null);
        await Fill(app);
        var expected = new List<Board.Open>();
        await InAll(app, async (services, store, boards) =>
        {
            await app.Scalar<object>($"UPDATE boards.boards SET version = version + 1 WHERE id = '{boards[7].Id.Value}'");
            var decisions = boards.Select(Change).ToList();
            expected.AddRange(boards.Select((board, i) => i == 7 ? board : decisions[i].ShouldBeAccepted()));
            await FeatureRuntime.CommitEach(store, UnitOfWork(services), decisions, boards, Loggers(services), Token);
        });

        foreach (var board in expected)
        {
            board.ShouldHaveSameContentAs(await app.Read(board.Id));
        }

        await CheckCounts(app, expected);

        static Decision<Board.Open> Change(Board.Open board, int i)
        {
            var (first, second) = (board.Columns[0], board.Columns[1]);
            return (i % 5) switch
            {
                0 => board.Arrange(first.With(Card.Create("new")), second),
                1 => board.Arrange(first.Holding(first.Cards[1].Say("b!"), first.Cards[0]), second),
                2 => board.Arrange(first.Holding(first.Cards[1]), second),
                3 => board.Arrange(second),
                _ => board.Arrange(first, second, Column.Create(Card.Create("x"), Card.Create("y"))),
            };
        }
    }

    [Fact]
    public async Task Cards_move_between_two_of_many_boards()
    {
        await using var app = await BoardApp.Start(postgres);
        await Fill(app);
        var expected = new List<Board.Open>();
        await InAll(app, async (services, store, boards) =>
        {
            var (from, to, other) = (boards[3], boards[20], boards[25]);
            var (first, moved) = (from.Columns[0], from.Columns[0].Cards[1].Say("moved"));
            await Save(to.Arrange(to.Columns[0].With(moved), to.Columns[1]), from.Arrange(first.Holding(first.Cards[0]), from.Columns[1]));

            // Nothing moves any more, so only this one is looked at.
            await Save(other.Arrange(other.Columns[1].With(Card.Create("later"))));

            async Task Save(params Decision<Board.Open>[] decisions)
            {
                foreach (var decision in decisions)
                {
                    Assert.True(store.Update(decision).Succeeded);
                    expected.Add(decision.ShouldBeAccepted());
                }

                Assert.True((await UnitOfWork(services).Commit(Token)).Succeeded);
            }

            expected.AddRange(boards.Where(board => board != from && board != to && board != other));
        });

        foreach (var board in expected)
        {
            board.ShouldHaveSameContentAs(await app.Read(board.Id));
        }

        await CheckCounts(app, expected);
    }

    [Fact]
    public async Task What_two_decisions_add_and_change_before_one_commit_is_saved()
    {
        await using var app = await BoardApp.Start(postgres);
        await Fill(app);
        Board.Open last = null!;
        await InAll(app, async (services, store, boards) =>
        {
            var card = Card.Create("draft");
            var first = boards[5].Arrange(boards[5].Columns[0], boards[5].Columns[1], Column.Create(card));
            Assert.True(store.Update(first).TryGetValue(out Board.Open? staged));
            var second = staged.Arrange(staged.Columns[0], staged.Columns[2].Holding(card.Say("final"), Card.Create("more")));
            Assert.True(store.Update(second).Succeeded);
            last = second.ShouldBeAccepted();
            Assert.True((await UnitOfWork(services).Commit(Token)).Succeeded);
        });

        last.ShouldHaveSameContentAs(await app.Read(last.Id));
    }

    [Fact]
    public async Task Many_are_removed_with_everything_in_them_except_the_one_that_conflicts()
    {
        await using var app = await BoardApp.Start(postgres);
        await Fill(app);
        await InAll(app, async (services, store, boards) =>
        {
            await app.Scalar<object>($"UPDATE boards.boards SET version = version + 1 WHERE id = '{boards[7].Id.Value}'");
            await FeatureRuntime.RemoveEach(store, UnitOfWork(services), boards.Select(board => board.Remove()), boards, Loggers(services), Token);
        });

        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.boards"));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns"));
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
    }

    /// <summary>Nobody but the application knows when it changes an entity of its own.</summary>
    [Fact]
    public async Task An_entity_of_the_application_is_saved_with_the_next_decision()
    {
        await using var app = await BoardApp.Start(postgres, options: options => options.ReplaceService<IModelCustomizer, WithErrands>());
        await Fill(app);
        await InAll(app, async (services, store, boards) =>
        {
            var errand = new Errand { Id = 1, Text = "new" };
            services.GetRequiredService<BoardsDb>().Set<Errand>().Add(errand);
            Assert.True((await UnitOfWork(services).Commit(Token)).Succeeded);

            await FeatureRuntime.CommitEach(store, UnitOfWork(services), Decide(), boards, Loggers(services), Token);

            IEnumerable<Decision<Board.Open>> Decide()
            {
                errand.Text = "changed";
                yield return boards[0].Add("card");
            }
        });

        Assert.Equal("changed", await app.Scalar<string>("SELECT \"Text\" FROM boards.errands"));
    }

    private static async Task Fill(BoardApp app) => Assert.True((await app.Commit((store, _) =>
    {
        for (var i = 0; i < Count; i++)
        {
            Assert.True(store.Add(Board.Start(
                BoardId.New(), "many", Column.Create(Card.Create("a"), Card.Create("b")), Column.Create(Card.Create("c")))).Succeeded);
        }

        return Task.FromResult<object>(true);
    })).Succeeded);

    private static Task InAll(BoardApp app, Func<IServiceProvider, Store, IReadOnlyList<Board.Open>, Task> work) => app.In(async services =>
    {
        var store = services.GetRequiredService<Store>();
        var boards = await store.List(new Titled("many"), 100, Token);
        Assert.Equal(Count, boards.Count);
        await work(services, store, boards);
        return true;
    });

    private static async Task CheckCounts(BoardApp app, IReadOnlyList<Board.Open> expected)
    {
        Assert.Equal(Count, expected.Count);
        Assert.Equal(expected.Sum(board => board.Columns.Count), await app.Scalar<long>("SELECT count(*) FROM boards.board_columns"));
        Assert.Equal(
            expected.Sum(board => board.Columns.Sum(column => column.Cards.Count)), await app.Scalar<long>("SELECT count(*) FROM boards.board_columns_cards"));
    }

    private static IUnitOfWork UnitOfWork(IServiceProvider services) => services.GetRequiredKeyedService<IUnitOfWork>("boards");

    private static ILoggerFactory Loggers(IServiceProvider services) => services.GetRequiredService<ILoggerFactory>();

    private sealed class Errand
    {
        public int Id { get; init; }

        public required string Text { get; set; }
    }

    private sealed class WithErrands(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder builder, DbContext context)
        {
            base.Customize(builder, context);
            builder.Entity<Errand>().ToTable("errands").Property(errand => errand.Id).ValueGeneratedNever();
        }
    }
}
