using System.Data.Common;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ryoiki.Integration.Tests;

public sealed class ClockTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_database_class_has_the_last_word_about_a_row()
    {
        await using var app = await BoardApp.Start(postgres);
        Assert.Equal("maybe_at: May be missing.", await app.Scalar<string>(
            """
            SELECT string_agg(attname || ': ' || col_description(attrelid, attnum), ', ') FROM pg_attribute
            WHERE attrelid = 'boards.clocks'::regclass AND col_description(attrelid, attnum) IS NOT NULL
            """));
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    public async Task A_date_time_of_any_kind_is_stored_in_utc(DateTimeKind kind)
    {
        await using var app = await BoardApp.Start(postgres);
        var (id, given) = (ClockId.New(), new DateTime(2027, 7, 1, 12, 0, 0, kind));
        var wall = new DateTime(2027, 7, 1, 8, 0, 0);
        Assert.True(Stamp.Parse(given).TryGetValue(out Stamp? stamp));
        var saved = await app.In(async services =>
        {
            services.GetRequiredService<IAggregateStore<Clock, ClockId>>().Add(Clock.Stop(id, given, given, stamp, wall));
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });

        Assert.True(saved.Succeeded);
        var expected = kind == DateTimeKind.Local ? given.ToUniversalTime() : DateTime.SpecifyKind(given, DateTimeKind.Utc);
        var read = await app.In(async services =>
            Assert.IsType<Clock.Stopped>(await services.GetRequiredService<IAggregateStore<Clock, ClockId>>().Find(id, Token)));
        Assert.All([read.At, read.Maybe!.Value, read.Stamp.Value], at => Assert.Equal((expected, DateTimeKind.Utc), (at, at.Kind)));
        Assert.Equal((wall, DateTimeKind.Unspecified), (read.Wall, read.Wall.Kind));
        Assert.Equal(expected, await app.Scalar<DateTime>("SELECT at FROM boards.clocks"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_aggregate_with_several_lists_is_loaded_as_it_was_at_one_moment(bool retries)
    {
        var meanwhile = new Meanwhile();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(meanwhile), database: retries ? npgsql => npgsql.EnableRetryOnFailure() : null);
        var id = TeamId.New();
        await app.In(async services =>
        {
            Store(services).Add(Team.Form(id, NonEmpty.Of(Member.Create("one")), Chore.Create("cook")));
            return await UnitOfWork(services).Commit(Token);
        });

        await app.In(async services =>
        {
            // Someone replaces the only member, after the team was read but before its members are.
            meanwhile.Run = () => Execute(app.Connection, """
                UPDATE boards.teams SET version = version + 1;
                DELETE FROM boards.team_members;
                DELETE FROM boards.team_chores;
                """);
            var team = Assert.IsType<Team.Working>(await Store(services).Find(id, Token));
            Assert.Null(meanwhile.Run);
            Assert.Equal(("one", "cook"), (team.Members[0].Name, Assert.Single(team.Chores).Name));

            Assert.True(Store(services).Update(team.Add(Chore.Create("clean"))).Succeeded);
            Assert.True((await UnitOfWork(services).Commit(Token)).TryGetValue(out Error? error));
            return Assert.IsType<Error.Conflict>(error);
        });

    }

    [Fact]
    public async Task Loading_again_after_a_lost_connection_keeps_nothing_of_the_first_attempt()
    {
        var meanwhile = new Meanwhile();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(meanwhile), database: npgsql => npgsql.EnableRetryOnFailure());
        var id = TeamId.New();
        await app.In(async services =>
        {
            Store(services).Add(Team.Form(id, NonEmpty.Of(Member.Create("one"))));
            return await UnitOfWork(services).Commit(Token);
        });

        await app.In(async services =>
        {
            meanwhile.Run = async () =>
            {
                await Execute(app.Connection, "UPDATE boards.teams SET version = version + 1; UPDATE boards.team_members SET name = 'two'");
                throw new NpgsqlException("The connection is gone.", new TimeoutException());
            };
            var team = Assert.IsType<Team.Working>(await Store(services).Find(id, Token));
            Assert.Equal("two", team.Members[0].Name);

            Assert.True(Store(services).Update(team.Add(Chore.Create("clean"))).Succeeded);
            Assert.True((await UnitOfWork(services).Commit(Token)).Succeeded);
            return true;
        });
    }

    private static IAggregateStore<Team, TeamId> Store(IServiceProvider services) => services.GetRequiredService<IAggregateStore<Team, TeamId>>();

    private static IUnitOfWork UnitOfWork(IServiceProvider services) => services.GetRequiredKeyedService<IUnitOfWork>("boards");

    private static async Task Execute(string connection, string sql)
    {
        await using var source = NpgsqlDataSource.Create(connection);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Does something once, between the first query of an aggregate and the next.</summary>
    private sealed class Meanwhile : DbCommandInterceptor
    {
        private int _queries;

        public Func<Task>? Run { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Run is { } run && ++_queries == 2)
            {
                Run = null;
                await run();
            }

            return result;
        }
    }
}
