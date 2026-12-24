using Boards;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>Any number of decisions in one commit, and loading by a list of IDs.</summary>
public sealed class SlideTests(Postgres postgres)
{
    private const string Order = "SELECT string_agg(position::text, ' ' ORDER BY id) FROM boards.slides";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_order_is_saved_as_a_whole()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);

        var response = await Arrange(app, [ids[0], ids[2], ids[1]]);
        Assert.True(response.TryGetValue(out ArrangeSlides.Response? arranged));
        Assert.Equal([0, 1, 2], arranged.Positions);
        Assert.Equal("0 2 1", await app.Scalar<string>(Order));
        Assert.Equal(3L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox"));
    }

    [Fact]
    public async Task One_rejection_holds_back_all_of_them_and_their_events()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);

        Assert.Equal(Slide.Fixed, Failure(await Arrange(app, [ids[2], ids[1], ids[0]])));
        Assert.IsType<Error.NotFound>(Failure(await Arrange(app, [ids[0], ids[1], SlideId.New()])));
        Assert.Equal("0 1 2", await app.Scalar<string>(Order));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox"));
    }

    [Fact]
    public async Task A_change_to_one_of_them_holds_back_all()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);
        var late = await Arrange(app, [ids[0], ids[2], ids[1]], async () =>
            Assert.Null(Failure(await Arrange(app, [ids[0], ids[1]]))));
        Assert.IsType<Error.Conflict>(Failure(late));
        Assert.Equal("0 1 2", await app.Scalar<string>(Order));
    }

    [Fact]
    public async Task None_at_all_is_fine()
    {
        await using var app = await BoardApp.Start(postgres);
        Assert.Null(Failure(await Arrange(app, [])));
    }

    [Fact]
    public async Task Lists_and_single_decisions_commit_together()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);

        Assert.True((await Replace(slides =>
            (slides[0].Hide(), slides.Skip(1).Select(slide => slide.MoveTo(slide.Position + 5)).AllOrNothing(), New(3, 4)))).TryGetValue(out ReplaceSlides.Response? response));
        Assert.Equal((ids[0], 2, 2), (response.Hidden, response.Moved, response.Added));
        Assert.Equal("6 7 3 4", await app.Scalar<string>(Order));

        // Whichever two of them it is.
        await Twice(slides => (slides[0].Hide(), slides.Select(slide => slide.MoveTo(9)).AllOrNothing(), New()));
        await Twice(slides => (slides[0].Hide(), New(), slides.Select(slide => slide.MoveTo(9)).AllOrNothing()));
        await Twice(slides => (slides[0].Hide(), new[] { slides[1].MoveTo(8) }.AllOrNothing(), new[] { slides[1].MoveTo(9) }.AllOrNothing()));
        await Twice(slides => (slides[0].Hide(), new[] { slides[1].MoveTo(8), slides[1].MoveTo(9) }.AllOrNothing(), New()));
        Assert.Equal("6 7 3 4", await app.Scalar<string>(Order));

        async Task Twice(Func<IReadOnlyList<Slide.Shown>, (Decision<Slide.Hidden>, AllOrNothing<Slide.Shown>, AllOrNothing<Slide.Shown>)> decide) =>
            Assert.Contains("twice", Assert.IsType<Error.Conflict>(Failure(await Replace(decide))).Message);

        Task<Result<ReplaceSlides.Response>> Replace(
            Func<IReadOnlyList<Slide.Shown>, (Decision<Slide.Hidden>, AllOrNothing<Slide.Shown>, AllOrNothing<Slide.Shown>)> decide) =>
            app.In(services =>
            {
                services.GetRequiredService<SlidePlan>().Decide = decide;
                return services.GetRequiredService<ReplaceSlides.Handler>().Handle(new(ids), Token);
            });

        static AllOrNothing<Slide.Shown> New(params int[] positions) =>
            positions.Select(_ => SlideId.New()).Order().Zip(positions, (id, position) => Slide.Show(id, position)).AllOrNothing();
    }

    [Fact]
    public async Task A_job_can_decide_all_or_nothing()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 1, 2);
        Assert.IsType<Delivery.Done>(await app.RunJob("close-gap", new CloseGap.Args(ids)));
        Assert.Equal("0 1", await app.Scalar<string>(Order));

        // The first one is fixed now, so the second does not move either.
        Assert.IsNotType<Delivery.Done>(await app.RunJob("close-gap", new CloseGap.Args(ids)));
        Assert.Equal("0 1", await app.Scalar<string>(Order));
    }

    [Fact]
    public async Task A_removed_aggregate_is_gone_with_its_children_and_says_so()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);

        Assert.IsType<Error.Conflict>(Failure(await Remove(app, ids[1], 7)));
        Assert.Equal(Slide.Fixed, Failure(await Remove(app, ids[0], 1)));
        Assert.True((await Remove(app, ids[1], 1)).TryGetValue(out RemoveSlide.Response? response));
        Assert.Equal(1, response.Position);
        Assert.IsType<Error.NotFound>(Failure(await Remove(app, ids[1], null)));

        Assert.Equal("0 2", await app.Scalar<string>(Order));
        Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.slide_notes"));
        Assert.Equal("boards.slide_removed", await app.Scalar<string>("SELECT string_agg(name, ',') FROM boards.outbox"));
    }

    [Fact]
    public async Task What_changed_in_the_meantime_is_not_removed()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1);
        Assert.IsType<Error.Conflict>(Failure(await Remove(app, ids[1], 1, async () => Assert.Null(Failure(await Arrange(app, ids))))));
        Assert.IsType<Error.Conflict>(Failure(await Remove(app, ids[1], null, async () => Assert.Null(Failure(await Remove(app, ids[1], null))))));
        Assert.Equal("0", await app.Scalar<string>(Order));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE name = 'boards.slide_removed'"));
    }

    [Fact]
    public async Task Several_are_removed_at_once_or_one_by_one()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2, 3, 4);

        Assert.Equal(Slide.Fixed, Failure(await RemoveAll([ids[1], ids[0]])));
        Assert.Equal("0 1 2 3 4", await app.Scalar<string>(Order));
        Assert.Null(Failure(await RemoveAll([ids[1], ids[2]])));
        Assert.Equal("0 3 4", await app.Scalar<string>(Order));

        Assert.IsType<Error.Conflict>(Failure(await app.In(services =>
            services.GetRequiredService<RemoveAndMove.Handler>().Handle(new(ids[3], ids[3]), Token))));
        Assert.Null(Failure(await app.In(services => services.GetRequiredService<RemoveAndMove.Handler>().Handle(new(ids[3], ids[4]), Token))));
        Assert.Equal("0 9", await app.Scalar<string>(Order));

        await app.Scalar<object>("UPDATE boards.slides SET state = 'Hidden', position = NULL, look = NULL");
        Assert.IsType<Delivery.Done>(await app.RunJob("sweep"));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.slides"));
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.slide_notes"));

        Task<Result<Success>> RemoveAll(IReadOnlyList<SlideId> of) =>
            app.In(services => services.GetRequiredService<RemoveSlides.Handler>().Handle(new(of), Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Children_that_move_elsewhere_survive_the_removal_of_their_parent(bool removedFirst)
    {
        await using var app = await BoardApp.Start(postgres);
        var from = await app.Open("from", Column.Create(Card.Create("a"), Card.Create("b")), Column.Create(Card.Create("c")));
        var to = await app.Open("to", Column.Create(Card.Create("d")));

        Assert.Null(Failure(await app.In(services => removedFirst
            ? services.GetRequiredService<JoinBoards.Handler>().Handle(new(to, from), Token)
            : services.GetRequiredService<JoinBoardsLast.Handler>().Handle(new(to, from), Token))));
        Assert.Equal(["d", "a", "b", "c"], await app.Cards(to));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.boards"));
    }

    [Fact]
    public async Task Any_collection_of_values_finds_the_same_in_the_database_and_in_memory()
    {
        await using var app = await BoardApp.Start(postgres);
        var ids = await Show(app, 0, 1, 2);
        SlideId[] some = [ids[2], ids[0], SlideId.New()];

        await Finds(new AnyOf([.. some]), 0, 2);
        await Finds(new AnyOf([]));
        await Finds(new AnyOfImmutable([.. some]), 0, 2);
        await Finds(new AnyOfNonEmpty(NonEmpty.From(some)!), 0, 2);
        await Finds(new LooksLike([Look.Loud, Look.Quiet], ["note 1", "note 2"], [0, 2]), 2);

        var any = new AnyOfArray(some);
        var found = await app.In(services => services.GetRequiredService<IAggregateStore<Slide, SlideId>>().List(any, 10, Token));
        Assert.Equal([ids[0], ids[2]], found.Select(slide => slide.Id));
        Assert.All(found, slide => Assert.True(any.IsSatisfiedBy(slide)));

        async Task Finds(ISpecification<Slide.Shown> specification, params int[] positions)
        {
            var all = await app.In(services => services.GetRequiredService<IAggregateStore<Slide, SlideId>>().List(new AnyOf(ids), 10, Token));
            var matching = await app.In(services => services.GetRequiredService<IAggregateStore<Slide, SlideId>>().List(specification, 10, Token));
            Assert.Equal(positions, matching.Select(slide => slide.Position));
            Assert.Equal(positions, all.Where(specification.IsSatisfiedBy).Select(slide => slide.Position));
        }
    }

    private static async Task<IReadOnlyList<SlideId>> Show(BoardApp app, params int[] positions)
    {
        var ids = positions.Select(_ => SlideId.New()).Order().ToList();
        Assert.Null(await app.In(async services =>
        {
            var store = services.GetRequiredService<IAggregateStore<Slide, SlideId>>();
            foreach (var (id, position) in ids.Zip(positions))
            {
                store.Add(Slide.Show(id, position, (Look)(position % 3), SlideNote.Create($"note {position}"))).TryGetValue(out Error? error);
                Assert.Null(error);
            }

            return (await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token)).TryGetValue(out Error? failure) ? failure : null;
        }));
        return ids;
    }

    private static Task<Result<ArrangeSlides.Response>> Arrange(BoardApp app, IReadOnlyList<SlideId> ids, Func<Task>? meanwhile = null) =>
        app.In(services =>
        {
            services.GetRequiredService<Pause>().Reached = meanwhile ?? (() => Task.CompletedTask);
            return services.GetRequiredService<ArrangeSlides.Handler>().Handle(new(ids), Token);
        });

    private static Task<Result<RemoveSlide.Response>> Remove(BoardApp app, SlideId id, long? version, Func<Task>? meanwhile = null) =>
        app.In(services =>
        {
            services.GetRequiredService<Pause>().Reached = meanwhile ?? (() => Task.CompletedTask);
            return services.GetRequiredService<RemoveSlide.Handler>().Handle(new(id, version), Token);
        });

    private static Error? Failure<T>(Result<T> result) where T : notnull => result.TryGetValue(out Error? error) ? error : null;
}
