using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Records that are stored in columns of their own instead of as JSON.</summary>
public sealed class ColumnsTests(Postgres postgres)
{
    private static readonly DateOnly Day = new(2027, 5, 1);

    private static readonly Plan Full = new(
        Day, 12, TripId.New(), Name("Ada"), Grade.Coarse, true, new DateTimeOffset(2027, 5, 1, 9, 0, 0, TimeSpan.FromHours(2)), Since.Parse(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(1))).ShouldSucceed());

    private static readonly Plan Sparse = new(Day.AddDays(3), 4, null, null, Grade.Fine, false, null);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_member_has_a_column()
    {
        await using var app = await BoardApp.Start(postgres);
        Assert.Equal(
            "id uuid NO,leader_name varchar NO,leader_phone text YES,plan_day date YES,plan_follows uuid YES,plan_grade text YES,plan_guide varchar YES,plan_is_quiet bool YES,"
            + "plan_leaves timestamptz YES,plan_seats int4 YES,plan_since timestamptz YES,state text NO,version int8 NO",
            await app.Scalar<string>("SELECT string_agg(column_name || ' ' || udt_name || ' ' || is_nullable, ',' ORDER BY column_name COLLATE \"C\") FROM information_schema.columns WHERE table_schema = 'boards' AND table_name = 'trips'"));
        Assert.Equal(
            "detour_platform YES,detour_town YES,id NO,parent_id NO,place_platform YES,place_town NO,position NO",
            await app.Scalar<string>("SELECT string_agg(column_name || ' ' || is_nullable, ',' ORDER BY column_name COLLATE \"C\") FROM information_schema.columns WHERE table_schema = 'boards' AND table_name = 'trip_halts'"));
    }

    [Fact]
    public async Task They_survive_a_round_trip()
    {
        await using var app = await BoardApp.Start(postgres);
        var (full, sparse) = (TripId.New(), TripId.New());
        await Add(app, full, Full, Halt.At("Ulm", 3, "Aalen"), Halt.At("Bonn"));
        await Add(app, sparse, Sparse);

        var loaded = await Load(app, full);
        Assert.Equal((Full, new Leader(Name("Leader"), null)), (loaded.Plan, loaded.Leader));
        Assert.Equal([(new Place("Ulm", 3), new Place("Aalen", null)), (new Place("Bonn", null), null)], loaded.Halts.Select(halt => (halt.Place, halt.Detour)));
        Assert.Equal(Sparse, (await Load(app, sparse)).Plan);
        Assert.Equal("2027-05-01 07:00", await app.Scalar<string>("SELECT to_char(plan_leaves AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI') FROM boards.trips WHERE plan_leaves IS NOT NULL"));
    }

    /// <summary>The record is a new one after every change, but most of it is still the same.</summary>
    [Fact]
    public async Task Only_the_members_that_changed_are_written()
    {
        var log = new List<string>();
        await using var app = await BoardApp.Start(postgres, options: options => options.LogTo(log.Add, [RelationalEventId.CommandExecuted]));
        var id = TripId.New();
        await Add(app, id, Full, Halt.At("Ulm", 3, "Aalen"), Halt.At("Bonn"));

        Assert.Equal("SET version = @, plan_seats = @", await Change(trip => trip.Change(plan => plan with { Seats = 13 })));
        Assert.Equal("SET version = @", await Change(trip => trip.Change(plan => plan with { })));
        Assert.Equal("SET version = @, plan_follows = @, plan_guide = @", await Change(trip => trip.Change(plan => plan with { Follows = null, Guide = null })));
        Assert.Equal((13, null), await Load(app, id) is { Plan: var plan } ? (plan.Seats, plan.Guide) : default);

        Assert.Equal("SET version = @|SET place_platform = @", await Change(trip => trip.Reroute(halt => halt.Place.Town == "Ulm" ? halt.From(4) : halt)));
        Assert.Equal("SET version = @|SET detour_platform = @, detour_town = @", await Change(trip => trip.Reroute(halt => halt.Straight())));
        Assert.Equal([(4, null), (null, null)], (await Load(app, id)).Halts.Select(halt => (halt.Place.Platform, halt.Detour)));

        async Task<string> Change(Func<Trip.Planned, Decision<Trip.Planned>> change)
        {
            log.Clear();
            await Transition<Trip.Planned, Trip.Planned>(app, id, change);
            return string.Join('|', log.SelectMany(entry => entry.Split('\n')).Where(line => line.TrimStart().StartsWith("UPDATE boards.trip", StringComparison.Ordinal))
                .Select(line => System.Text.RegularExpressions.Regex.Replace(line[line.IndexOf("SET", StringComparison.Ordinal)..].Trim(), @"@\w+", "@")).Order(StringComparer.Ordinal).OrderBy(line => line.Contains("version") ? 0 : 1));
        }
    }

    [Fact]
    public async Task A_state_without_one_has_none()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = TripId.New();
        await Add(app, id, Full);
        await Transition<Trip.Planned, Trip.Postponed>(app, id, trip => trip.Postpone());
        Assert.Null((await Load<Trip.Postponed>(app, id)).Plan);
        Assert.True(await app.Scalar<bool>("SELECT num_nulls(plan_day, plan_seats, plan_follows, plan_guide, plan_grade, plan_is_quiet, plan_leaves, plan_since) = 8 FROM boards.trips"));

        await Transition<Trip.Postponed, Trip.Planned>(app, id, trip => trip.Resume(Sparse));
        Assert.Equal(Sparse, (await Load(app, id)).Plan);
        await Transition<Trip.Planned, Trip.Postponed>(app, id, trip => trip.Postpone(Full));
        Assert.Equal(Full, (await Load<Trip.Postponed>(app, id)).Plan);

        // A row that somebody has changed by hand is not half a trip.
        await app.Scalar<object>("UPDATE boards.trips SET state = 'Planned', plan_day = NULL, plan_seats = NULL, plan_grade = NULL, plan_is_quiet = NULL");
        await Assert.ThrowsAsync<CorruptStateException>(() => Load(app, id));
    }

    [Fact]
    public async Task Queries_can_look_into_them()
    {
        await using var app = await Prepared();
        Assert.Equal([1, 2], await Seats(app, trips => trips.Where(row => row.Plan!.Day <= Day.AddDays(1))));
        Assert.Equal([2], await Seats(app, trips => trips.Where(row => row.Plan!.Guide!.Value.ToLower().StartsWith("be"))));
        Assert.Equal([1, 3], await Seats(app, trips => trips.Where(row => row.Plan!.Guide == Name("Ada"))));
        Assert.Equal([1, 3], await Seats(app, trips => trips.Where(row => row.Plan!.Grade == Grade.Coarse && row.Plan.IsQuiet)));
        Assert.Equal([3], await Seats(app, trips => trips.Where(row => row.Halts.Any(halt => halt.Place.Town == "Ulm" && halt.Place.Platform > 2))));
        var second = Full with { Seats = 2, Guide = Name("Bea"), Day = Day.AddDays(1), Grade = Grade.Fine };
        Assert.Equal([2], await Seats(app, trips => trips.Where(row => row.Plan == second)));
        Assert.Equal(4, await app.In(services => Trips(services).CountAsync(row => row.Leader.Name.Value == "Leader", Token)));
        Assert.Equal((1, 3), await app.In(async services => (await Trips(services).CountAsync(row => row.Plan == null, Token), await Trips(services).CountAsync(row => row.Plan != null, Token))));
        Assert.Equal(6, await app.In(services => Trips(services).SumAsync(row => row.Plan!.Seats, Token)));
        Assert.Equal([("Ada", 2), ("Bea", 1)], (await app.In(services => Trips(services).Where(row => row.Plan != null).GroupBy(row => row.Plan!.Guide)
            .Select(group => new { group.Key, Count = group.Count() }).ToListAsync(Token))).Select(group => (group.Key!.Value, group.Count)).Order());

        // The whole record, and what is computed from it.
        var plans = await app.In(services => Trips(services).OrderBy(row => row.Plan!.Seats).Select(row => new { row.Plan, IsLarge = row.Plan != null && row.Plan.IsLarge }).ToListAsync(Token));
        Assert.Equal([1, 2, 3, null], plans.Select(row => row.Plan?.Seats));
    }

    [Theory]
    [InlineData("2027-05-01", "A", "Ulm", 2)]
    [InlineData("2027-05-01", "", "Ulm", 3)]
    [InlineData("2027-05-02", "", "Ulm", 2)]
    [InlineData("2027-05-01", "", "Bonn", 1)]
    [InlineData("2027-05-01", "", "Rom", 0)]
    public async Task A_specification_can_look_into_them(string from, string guide, string town, int count)
    {
        await using var app = await Prepared();
        var suits = new Suits(DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture), guide, town);
        var found = await app.In(services => Store(services).List(suits, 10, Token));
        var all = await app.In(services => Store(services).List(new Suits(DateOnly.MinValue, "", "Ulm") | !(ISpecification<Trip.Planned>)new Suits(DateOnly.MinValue, "", "Ulm"), 10, Token));
        Assert.Equal((count, count, 3), (found.Count, all.Count(suits.IsSatisfiedBy), all.Count));
    }

    /// <summary>A trip without a plan has no seats either, although their type cannot be null.</summary>
    [Theory]
    [InlineData("seats", new[] { 1, 2, 3, 0 })]
    [InlineData("seats desc", new[] { 3, 2, 1, 0 })]
    [InlineData("grade", new[] { 1, 3, 2, 0 })]
    [InlineData("quiet", new[] { 1, 2, 3, 0 })]
    [InlineData("guide desc", new[] { 2, 1, 3, 0 })]
    [InlineData("leaves", new[] { 1, 2, 3, 0 })]
    [InlineData("leader", new[] { 1, 2, 3, 0 })]
    public async Task Pages_can_be_sorted_by_them(string by, int[] expected)
    {
        await using var app = await Prepared();
        foreach (var size in new[] { 1, 3 })
        {
            List<int> there = [], back = [];
            var page = await Read(null, size);
            for (there.AddRange(page.Items); page.Next is not null; there.AddRange(page.Items))
            {
                page = await Read(page.Next, size);
            }

            for (back.AddRange(page.Items); page.Previous is not null; back.InsertRange(0, page.Items))
            {
                page = await Read(page.Previous, size);
            }

            Assert.Equal(expected, there);
            Assert.Equal(expected, back);
        }

        Task<Page<int>> Read(Cursor? cursor, int size) => app.In(async services => (await Sorted(Trips(services))
            .ToPage(cursor, size, row => row.Plan == null ? 0 : row.Plan.Seats, cancellationToken: Token)).ShouldSucceed());

        IOrderedQueryable<TripRow> Sorted(IQueryable<TripRow> trips) => by switch
        {
            "seats" => trips.OrderBy(row => row.Plan!.Seats),
            "seats desc" => trips.OrderByDescending(row => row.Plan!.Seats),
            "grade" => trips.OrderBy(row => row.Plan!.Grade).ThenBy(row => row.Plan!.Seats),
            "quiet" => trips.OrderBy(row => row.Plan!.IsQuiet).ThenBy(row => row.Plan!.Seats),
            "guide desc" => trips.OrderByDescending(row => row.Plan!.Guide).ThenBy(row => row.Plan!.Seats),
            "leaves" => trips.OrderBy(row => row.Plan!.Leaves).ThenBy(row => row.Plan!.Day).ThenBy(row => row.Plan!.Seats),
            _ => trips.OrderBy(row => row.Leader.Name).ThenBy(row => row.Plan!.Seats),
        };
    }

    private static WareName Name(string text) => WareName.Parse(text).ShouldSucceed();

    private static IQueryable<TripRow> Trips(IServiceProvider services) => services.GetRequiredService<BoardsDb.Reads>().Trips;

    private static IAggregateStore<Trip, TripId> Store(IServiceProvider services) => services.GetRequiredService<IAggregateStore<Trip, TripId>>();

    private static Task<List<int>> Seats(BoardApp app, Func<IQueryable<TripRow>, IQueryable<TripRow>> query) =>
        app.In(services => query(Trips(services)).OrderBy(row => row.Plan!.Seats).Select(row => row.Plan!.Seats).ToListAsync(Token));

    private static Task<Trip.Planned> Load(BoardApp app, TripId id) => Load<Trip.Planned>(app, id);

    private static Task<TState> Load<TState>(BoardApp app, TripId id) where TState : Trip =>
        app.In(async services => (await Store(services).Load<TState>(id, Token)).ShouldSucceed());

    private static Task Add(BoardApp app, TripId id, Plan plan, params Halt[] halts) => app.In(async services =>
    {
        Store(services).Add(Trip.Start(id, new(Name("Leader"), null), plan, halts)).ShouldSucceed();
        return await Commit(services);
    });

    private static Task Transition<TFrom, TTo>(BoardApp app, TripId id, Func<TFrom, Decision<TTo>> change) where TFrom : Trip where TTo : Trip => app.In(async services =>
    {
        Store(services).Update(change((await Store(services).Load<TFrom>(id, Token)).ShouldSucceed())).ShouldSucceed();
        return await Commit(services);
    });

    private static async Task<bool> Commit(IServiceProvider services)
    {
        var result = await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        Assert.True(result.Succeeded, result.ToString());
        return true;
    }

    /// <summary>Three planned trips with 1, 2 and 3 seats, and one without a plan.</summary>
    private async Task<BoardApp> Prepared()
    {
        var app = await BoardApp.Start(postgres);
        await Add(app, TripId.New(), Full with { Seats = 1 }, Halt.At("Ulm"));
        await Add(app, TripId.New(), Full with { Seats = 2, Guide = Name("Bea"), Day = Day.AddDays(1), Grade = Grade.Fine }, Halt.At("Ulm", 2), Halt.At("Bonn", 9));
        await Add(app, TripId.New(), Full with { Seats = 3, Day = Day.AddDays(2) }, Halt.At("Ulm", 3, "Aalen"));
        var none = TripId.New();
        await Add(app, none, Sparse);
        await Transition<Trip.Planned, Trip.Postponed>(app, none, trip => trip.Postpone());
        return app;
    }
}

file static class Results
{
    public static T ShouldSucceed<T>(this Result<T> result) where T : notnull => result.TryGetValue(out T? value) ? value : throw new ArgumentException(result.ToString());
}
