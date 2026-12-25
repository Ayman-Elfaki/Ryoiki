using System.Data.Common;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>Loading by ID is compiled once. That must not make the options of one host those of another.</summary>
public sealed class CompiledQueryTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hosts_with_the_same_model_keep_their_own_options()
    {
        var (one, two) = (new Reads(), new Reads());
        await using var whole = await BoardApp.Start(postgres, options: options => options.AddInterceptors(one));
        await using var split = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(two), database: npgsql => npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
        Assert.Same(
            await whole.In(services => Task.FromResult(services.GetRequiredService<BoardsDb>().Model)),
            await split.In(services => Task.FromResult(services.GetRequiredService<BoardsDb>().Model)));

        Assert.Equal((1, 2, 1, 2), (await Load(whole, one), await Load(split, two), await Load(whole, one), await Load(split, two)));
    }

    /// <summary>How many queries it takes to load an aggregate with one list.</summary>
    private static async Task<int> Load(BoardApp app, Reads reads)
    {
        var id = LockerId.New();
        Assert.True((await app.In(async services =>
        {
            var locker = Locker.Rent(id, OfficeId.New(), "a");
            Assert.True(services.GetRequiredService<IAggregateStore<Locker, LockerId>>().Add(locker).Succeeded);
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        })).Succeeded);

        reads.Count = 0;
        Assert.IsType<Locker.Rented>(await app.In(services => services.GetRequiredService<IAggregateStore<Locker, LockerId>>().Find(id, Token)));
        return reads.Count;
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count += command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) ? 1 : 0;
            return new(result);
        }
    }
}
