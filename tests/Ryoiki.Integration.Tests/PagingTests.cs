using System.Buffers.Text;
using System.Text;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

public sealed class PagingTests(Postgres postgres)
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.FromHours(2));

    /// <summary>The keys that many wares share, and the ones that a ware without a price does not have.</summary>
    private static readonly Dictionary<string, Func<IQueryable<WareRow>, IOrderedQueryable<WareRow>>> Orders = new()
    {
        ["id"] = wares => wares.OrderBy(row => row.Id),
        ["newest"] = wares => wares.OrderByDescending(row => row.Id),
        ["name"] = wares => wares.OrderBy(row => row.Name),
        ["name desc"] = wares => wares.OrderByDescending(row => row.Name),
        ["lower name"] = wares => wares.OrderBy(row => row.Name.Value.ToLower()),
        ["price"] = wares => wares.OrderBy(row => row.Price),
        ["price desc"] = wares => wares.OrderByDescending(row => row.Price),
        ["price or none"] = wares => wares.OrderByDescending(row => row.Price == null ? 0 : row.Price.Value),
        ["since desc, name"] = wares => wares.OrderByDescending(row => row.Since).ThenBy(row => row.Name),
        ["name, price desc"] = wares => wares.OrderBy(row => row.Name).ThenByDescending(row => row.Price),
        ["price desc, since"] = wares => wares.OrderByDescending(row => row.Price).ThenBy(row => row.Since).ThenByDescending(row => row.Name),
        ["grade"] = wares => wares.OrderBy(row => row.Grade),
        ["grade desc"] = wares => wares.OrderByDescending(row => row.Grade),
        ["dear"] = wares => wares.OrderBy(row => row.IsDear),
        ["dear desc"] = wares => wares.OrderByDescending(row => row.IsDear).ThenBy(row => row.State),
        ["offered first"] = wares => wares.OrderByDescending(row => row.State == "Offered").ThenBy(row => row.Name),
        ["replaces"] = wares => wares.OrderBy(row => row.Replaces),
        ["replaces desc"] = wares => wares.OrderByDescending(row => row.Replaces),
        ["parts desc"] = wares => wares.OrderByDescending(row => row.Parts.Count),
        ["version"] = wares => wares.OrderBy(row => row.Version),
    };

    public static TheoryData<string> Names => [.. Orders.Keys];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Pages_lead_through_the_whole_list_and_back(string order)
    {
        await using var app = await Prepared();
        var all = await Walk(app, order, 100);
        Assert.Equal(12, all.Count);
        Assert.Equal(12, all.Distinct().Count());
        foreach (var size in new[] { 1, 3, 4, 12 })
        {
            Assert.Equal(all, await Walk(app, order, size));
        }
    }

    [Theory]
    [InlineData("price")]
    [InlineData("price desc")]
    [InlineData("since desc, name")]
    public async Task What_has_no_value_comes_last(string order)
    {
        await using var app = await Prepared();
        var states = await app.In(services => Wares(services).ToDictionaryAsync(row => row.Id, row => row.State, Token));
        Assert.Equal(
            [.. Enumerable.Repeat("Offered", 8), .. Enumerable.Repeat("Gone", 4)], (await Walk(app, order, 3)).Select(id => states[id]));
    }

    [Fact]
    public async Task Nothing_is_repeated_or_left_out_when_the_list_changes()
    {
        await using var app = await Prepared();
        var all = await Walk(app, "name", 100);
        var first = await Read(app, "name", null, 4);
        await app.Scalar<object>($"DELETE FROM boards.wares WHERE id IN ('{all[0]}', '{all[3]}')");
        Assert.Equal(all[4..8], (await Read(app, "name", first.Next, 4)).Items);
    }

    [Fact]
    public async Task A_page_has_the_size_that_was_asked_for_within_limits()
    {
        await using var app = await Prepared();
        Assert.Single((await Read(app, "id", null, 0)).Items);
        Assert.Single((await Read(app, "id", null, -5)).Items);
        Assert.Equal(12, (await Read(app, "id", null, int.MaxValue)).Items.Count);
        var (page, total) = await app.In(async services =>
        {
            var wares = Wares(services);
            return (
                Value(await wares.OrderBy(row => row.Id).ToPage(null, 50, row => row.Id, maxSize: 5, cancellationToken: Token)),
                Value(await wares.Where(row => row.State == "Gone").OrderBy(row => row.Id).ToPage(null, 1, row => row.Id, withTotal: true, cancellationToken: Token)));
        });
        Assert.Equal((5, null), (page.Items.Count, page.Total));
        Assert.Equal((1, 4), (total.Items.Count, total.Total));
    }

    [Fact]
    public async Task An_empty_list_has_no_other_pages()
    {
        await using var app = await BoardApp.Start(postgres);
        var page = await Read(app, "name", null, 5);
        Assert.Empty(page.Items);
        Assert.Null(page.Next ?? page.Previous);
    }

    [Fact]
    public async Task A_cursor_only_fits_the_list_it_came_from()
    {
        await using var app = await Prepared();
        var cursor = (await Read(app, "name", null, 2)).Next!;
        Assert.Equal("cursor", Refused(await Try(app, "name desc", cursor)));
        Assert.Equal("cursor", Refused(await Try(app, "price", cursor)));
        Assert.True((await Try(app, "name", cursor)).Succeeded);

        // It survives the way to the client and back.
        Assert.True(Cursor.Parse(cursor.Value).TryGetValue(out Cursor? back));
        Assert.Equal(cursor, back);
        Assert.True((await Try(app, "name", back)).Succeeded);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not a cursor")]
    [InlineData("e30")]
    [InlineData("bnVsbA")]
    [InlineData("eyJsIjoiYSJ9")]
    [InlineData("_-8")]
    public void Anything_else_is_not_a_cursor(string? text) => Assert.True(Cursor.Parse(text).TryGetValue(out Error? _));

    /// <summary>Its content is not signed, so whatever someone puts there has to be a refusal and never a failure.</summary>
    [Theory]
    [InlineData("price desc", "[]")]
    [InlineData("price desc", "[1]")]
    [InlineData("price desc", "[\"x\", \"01930000-0000-7000-8000-000000000000\"]")]
    [InlineData("price desc", "[1, null]")]
    [InlineData("price desc", "[1, \"x\"]")]
    [InlineData("price desc", "[1e999, \"01930000-0000-7000-8000-000000000000\"]")]
    [InlineData("name", "[null, \"01930000-0000-7000-8000-000000000000\"]")]
    [InlineData("name", "[\"a\\u0000\", \"01930000-0000-7000-8000-000000000000\"]")]
    [InlineData("name", "[\"\\ud800\", \"01930000-0000-7000-8000-000000000000\"]")]
    [InlineData("name", "[{}, \"01930000-0000-7000-8000-000000000000\"]")]
    public async Task A_forged_cursor_is_refused(string order, string keys)
    {
        await using var app = await Prepared();
        var real = Encoding.UTF8.GetString(Base64Url.DecodeFromChars((await Read(app, order, null, 2)).Next!.Value));
        var forged = $"{real[..real.IndexOf("\"k\":", StringComparison.Ordinal)]}\"k\":{keys},\"b\":false}}";
        Assert.True(Cursor.Parse(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(forged))).TryGetValue(out Cursor? cursor));
        Assert.Equal("cursor", Refused(await Try(app, order, cursor)));
    }

    [Fact]
    public async Task Time_of_another_zone_is_the_same_time()
    {
        await using var app = await Prepared();
        var real = Encoding.UTF8.GetString(Base64Url.DecodeFromChars((await Read(app, "since desc, name", null, 2)).Next!.Value));
        var forged = $"{real[..real.IndexOf("\"k\":", StringComparison.Ordinal)]}\"k\":[\"2027-01-02T23:00:00+09:00\",\"\",\"01930000-0000-7000-8000-000000000000\"],\"b\":false}}";
        Assert.True(Cursor.Parse(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(forged))).TryGetValue(out Cursor? cursor));
        Assert.True((await Try(app, "since desc, name", cursor)).Succeeded);
    }

    [Fact]
    public async Task Ids_are_compared_as_postgres_does()
    {
        await using var app = await Prepared();
        var ids = await app.In(services => Wares(services).OrderBy(row => row.Id).Select(row => row.Id).ToListAsync(Token));
        Assert.Equal(ids.Order(), ids);
        var middle = ids[5];
        Assert.Equal(ids[..5], await app.In(services => Wares(services).Where(row => row.Id < middle).OrderBy(row => row.Id).Select(row => row.Id).ToListAsync(Token)));
        Assert.Equal(ids[5..], await app.In(services => Wares(services).Where(row => row.Id >= middle).OrderBy(row => row.Id).Select(row => row.Id).ToListAsync(Token)));
        Assert.True(ids[0] < ids[1] && ids[1] > ids[0] && ids[0] <= ids[1] && ids[1] >= ids[0]);
    }

    /// <summary>Goes forward to the end, and back to the start.</summary>
    private static async Task<List<WareId>> Walk(BoardApp app, string order, int size)
    {
        List<IReadOnlyList<WareId>> there = [], back = [];
        var page = await Read(app, order, null, size);
        Assert.Null(page.Previous);
        for (there.Add(page.Items); page.Next is not null; there.Add(page.Items))
        {
            page = await Read(app, order, page.Next, size);
        }

        for (back.Add(page.Items); page.Previous is not null; back.Insert(0, page.Items))
        {
            page = await Read(app, order, page.Previous, size);
            Assert.NotNull(page.Next);
        }

        Assert.Equal(there.SelectMany(ids => ids), back.SelectMany(ids => ids));
        return [.. there.SelectMany(ids => ids)];
    }

    private static async Task<Page<WareId>> Read(BoardApp app, string order, Cursor? cursor, int size) => Value(await Try(app, order, cursor, size));

    private static Task<Result<Page<WareId>>> Try(BoardApp app, string order, Cursor? cursor, int size = 2) =>
        app.In(services => Orders[order](Wares(services)).ToPage(cursor, size, row => row.Id, cancellationToken: Token));

    private static string Refused<T>(Result<T> result) where T : notnull =>
        result.TryGetValue(out Error? error) ? Assert.Single(Assert.IsType<Error.Validation>(error).Violations).Path : "it was not refused";

    private static T Value<T>(Result<T> result) where T : notnull => result.TryGetValue(out T? value) ? value : throw new ArgumentException(result.ToString());

    private static IQueryable<WareRow> Wares(IServiceProvider services) => services.GetRequiredService<BoardsDb.Reads>().Wares;

    /// <summary>Twelve wares with repeated names, prices and dates. Every third one is gone.</summary>
    private async Task<BoardApp> Prepared()
    {
        var app = await BoardApp.Start(postgres);
        await app.In(async services =>
        {
            var store = services.GetRequiredService<IAggregateStore<Ware, WareId>>();
            WareId? last = null;
            for (var i = 0; i < 12; i++)
            {
                var id = WareId.New();
                var part = WarePart.Create(Value(WareName.Parse("Part")), Value(Pieces.Parse(1)), Value(Price.Parse(1)));
                Assert.True(store.Add(Ware.Offer(
                    id, i % 4 == 0 ? null : last, Value(WareName.Parse(i % 5 == 0 ? "tea" : $"Tea {i % 5}")), Value(Price.Parse(i % 4 * 40.5m)),
                    Value(Since.Parse(Start.AddDays(i % 3).AddMicroseconds(i % 2))), [.. Enumerable.Range(0, i % 2).Select(_ => part)])).Succeeded);
                last = id;
            }

            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });
        await app.Scalar<object>(
            "UPDATE boards.wares SET state = 'Gone', price = NULL, since = NULL, grade = NULL, is_dear = NULL, maker = NULL, replaces = NULL "
            + "WHERE id IN (SELECT id FROM (SELECT id, row_number() OVER (ORDER BY id) AS n FROM boards.wares) AS numbered WHERE n % 3 = 0)");
        return app;
    }
}
