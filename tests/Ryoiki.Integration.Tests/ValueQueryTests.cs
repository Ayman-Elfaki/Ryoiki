using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>What queries can do with the value inside of a value object.</summary>
public sealed class ValueQueryTests(Postgres postgres)
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.FromHours(2));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Text_can_be_searched_and_sorted()
    {
        await using var app = await Prepared();
        Assert.Equal(["Copper Kettle", "Kettle"], await Names(app, wares => wares.Where(row => EF.Functions.ILike(row.Name.Value, "%KETTLE%"))));
        Assert.Equal(["Kettle"], await Names(app, wares => wares.Where(row => row.Name.Value.StartsWith("Ket"))));
        Assert.Equal(["Copper Kettle"], await Names(app, wares => wares.Where(row => row.Name.Value.ToLower().Contains("copper"))));
        Assert.Equal(["Cup"], await Names(app, wares => wares.Where(row => row.Name.Value.Length == 3 && row.Name.Value.EndsWith("p"))));
        Assert.Equal(["Kettle", "Cup", "Copper Kettle"], await app.In(services => Wares(services)
            .OrderByDescending(row => row.Name.Value).Select(row => row.Name.Value).ToListAsync(Token)));
        Assert.Equal([2], await app.In(services => Wares(services)
            .GroupBy(row => row.Name.Value.Substring(0, 1)).Where(group => group.Key == "C").Select(group => group.Count()).ToListAsync(Token)));
    }

    [Fact]
    public async Task Numbers_and_times_can_be_calculated_with()
    {
        await using var app = await Prepared();
        Assert.Equal((132.25m, 109.5m, 2.75m), await app.In(async services => (
            await Wares(services).SumAsync(row => row.Price!.Value, Token),
            await Wares(services).MaxAsync(row => row.Price!.Value, Token),
            await Wares(services).MinAsync(row => row.Price!.Value, Token))));
        Assert.Equal(["Copper Kettle"], await Names(app, wares => wares.Where(row => row.Price!.Value * 2 > 200)));
        Assert.Equal(["Cup"], await Names(app, wares => wares.Where(row => row.Since!.Value.AddDays(1) > Start.AddDays(2))));
        Assert.Equal(["Cup"], await Names(app, wares => wares.Where(row => row.Since!.Value > Start.AddDays(1))));
        Assert.Equal([2], await app.In(services => Wares(services).Where(row => row.Since!.Value.Day == 2).Select(row => row.Since!.Value.Day).ToListAsync(Token)));
    }

    [Fact]
    public async Task A_missing_value_is_null()
    {
        await using var app = await Prepared();
        await app.Scalar<object>("UPDATE boards.wares SET state = 'Gone', price = NULL, since = NULL WHERE name = 'Cup'");
        Assert.Equal(129.5m, await app.In(services => Wares(services).SumAsync(row => row.Price!.Value, Token)));
        Assert.Equal(["Copper Kettle", "Kettle"], await Names(app, wares => wares.Where(row => row.Price!.Value < 1000)));
        Assert.Equal([null, 20m, 109.5m], (await app.In(services => Wares(services).Select(row => (decimal?)row.Price!.Value).ToListAsync(Token))).Order());
    }

    [Fact]
    public async Task Children_are_summed_in_the_database()
    {
        await using var app = await Prepared();
        var totals = await app.In(services => Wares(services).OrderBy(row => row.Name).Select(row => new
        {
            Total = row.Parts.Sum(part => part.Pieces.Value * part.Price.Value),
            Lids = row.Parts.Count(part => part.Name.Value.Contains("Lid")),
        }).ToListAsync(Token));
        Assert.Equal([(8.5m, 1), (0m, 0), (3m, 0)], totals.Select(ware => (ware.Total, ware.Lids)));

        var sql = await app.In(services => Task.FromResult(Wares(services).Select(row => row.Parts.Sum(part => part.Price.Value)).ToQueryString()));
        Assert.Contains("sum(", sql);
    }

    [Fact]
    public async Task What_the_caller_has_can_be_compared_as_well()
    {
        await using var app = await Prepared();
        var cup = Name("Cup");
        string[] names = ["Cup", "Kettle"];
        Assert.Equal(["Cup"], await Names(app, wares => wares.Where(row => row.Name.Value == cup.Value)));
        Assert.Equal(["Cup", "Kettle"], await Names(app, wares => wares.Where(row => names.Contains(row.Name.Value))));

        var id = await app.In(services => Wares(services).Where(row => row.Name == cup).Select(row => row.Id).SingleAsync(Token));
        Assert.Equal(["Cup"], await Names(app, wares => wares.Where(row => row.Id.Value == id.Value)));
    }

    [Fact]
    public async Task An_id_that_may_be_missing_is_compared()
    {
        await using var app = await Prepared();
        var first = await app.In(services => Wares(services).Where(row => row.Name.Value == "Kettle").Select(row => row.Id).SingleAsync(Token));
        Assert.Equal(["Copper Kettle"], await Names(app, wares => wares.Where(row => row.Replaces!.Value.Value == first.Value)));
        Assert.Equal(["Cup", "Kettle"], await Names(app, wares => wares.Where(row => row.Replaces == null)));
    }

    /// <summary>Only a column can be cast. Everything else is an object by then.</summary>
    [Fact]
    public async Task A_value_that_is_not_a_column_is_still_read_in_the_last_projection()
    {
        await using var app = await Prepared();
        Assert.Equal(["Copper Kettle", "Cup", "Kettle"], await app.In(services => Wares(services)
            .OrderBy(row => row.Name).Select(row => row.Maker!.Name.Value).ToListAsync(Token)));
        Assert.Equal(["Copper Kettle!", "Cup!", "Kettle!"], await app.In(services => Wares(services)
            .OrderBy(row => row.Name).Select(row => Loud(row.Name).Value).ToListAsync(Token)));
        Assert.Equal(["Copper Kettle", "Cup", "Kettle"], (await app.In(services => Wares(services)
            .GroupBy(row => row.Name).Select(group => group.Key.Value).ToListAsync(Token))).Order());
    }

    [Theory]
    [InlineData("Copper", 6, 1)]
    [InlineData("Copper", 6.01, 0)]
    [InlineData("copper", 1, 0)]
    [InlineData("", 1, 2)]
    public async Task A_specification_means_the_same_in_both_places(string start, double least, int count)
    {
        await using var app = await Prepared();
        var costly = new Costly(start, (decimal)least);
        var (found, all) = await app.In(async services =>
        {
            var store = services.GetRequiredService<IAggregateStore<Ware, WareId>>();
            return (await store.List(costly, 10, Token), await store.List(new Costly("", 0), 10, Token));
        });
        Assert.Equal(count, found.Count);
        Assert.Equal(count, all.Count(costly.IsSatisfiedBy));
    }

    private static WareName Loud(WareName name) => Name(name.Value + "!");

    private static IQueryable<WareRow> Wares(IServiceProvider services) => services.GetRequiredService<BoardsDb.Reads>().Wares;

    private static Task<List<string>> Names(BoardApp app, Func<IQueryable<WareRow>, IQueryable<WareRow>> query) =>
        app.In(services => query(Wares(services)).OrderBy(row => row.Name).Select(row => row.Name.Value).ToListAsync(Token));

    private static WareName Name(string text) => Valid(WareName.Parse(text));

    private static T Valid<T>(Result<T> result) where T : notnull => result.TryGetValue(out T? value) ? value : throw new ArgumentException(result.ToString());

    private async Task<BoardApp> Prepared()
    {
        var app = await BoardApp.Start(postgres);
        await app.In(async services =>
        {
            var store = services.GetRequiredService<IAggregateStore<Ware, WareId>>();
            WareId? last = null;
            Add("Kettle", 20, 0, ("Handle", 2, 1.5m));
            Add("Copper Kettle", 109.5m, 1, ("Lid", 1, 2.5m), ("Handle", 2, 3m));
            last = null;
            Add("Cup", 2.75m, 3);
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);

            void Add(string name, decimal price, int day, params (string Name, int Pieces, decimal Price)[] parts)
            {
                var id = WareId.New();
                Assert.True(store.Add(Ware.Offer(id, last, Name(name), Valid(Price.Parse(price)), Valid(Since.Parse(Start.AddDays(day))),
                    [.. parts.Select(part => WarePart.Create(Name(part.Name), Valid(Pieces.Parse(part.Pieces)), Valid(Price.Parse(part.Price))))])).Succeeded);
                last = id;
            }
        });
        return app;
    }
}
