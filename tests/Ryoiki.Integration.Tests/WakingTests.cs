using System.Collections.Concurrent;
using System.Data.Common;
using Boards;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ryoiki.Integration.Tests;

/// <summary>A commit wakes the workers of its module on every host in this process, so what other tests do would be counted as well.</summary>
[CollectionDefinition(nameof(WakingTests), DisableParallelization = true)]
[Collection(nameof(WakingTests))]
public sealed class WakingTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Looking for work costs several queries, so a commit without any must not make the workers look.</summary>
    [Fact]
    public async Task Only_a_commit_with_work_wakes_the_workers()
    {
        var sql = new Statements();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(sql),
            workers: options => (options.Enabled, options.PollInterval) = (true, TimeSpan.FromMinutes(10)));
        await app.Start();
        await sql.Quiet();

        for (var i = 0; i < 5; i++)
        {
            await app.Open("board");
        }

        await Task.Delay(500, Token);
        Assert.Equal(0, sql.Looks);

        await app.Enqueue(jobs => Remind.Enqueue(jobs, new Remind.Args("now"), DateTimeOffset.UtcNow));
        for (var i = 0; i < 200 && await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL") == 0; i++)
        {
            await Task.Delay(50, Token);
        }

        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL"));
        await app.Stop();
    }
}

/// <summary>Remembers what was updated, and how often someone looked for work.</summary>
internal sealed class Statements : DbCommandInterceptor
{
    private readonly ConcurrentQueue<string> _updates = [];
    private int _looks;

    public IReadOnlyCollection<string> Updates => _updates;

    public int Looks => Volatile.Read(ref _looks);

    public void Clear() => _updates.Clear();

    /// <summary>Waits until the workers have nothing more to look at, and starts to count.</summary>
    public async Task Quiet()
    {
        for (var seen = -1; seen != Looks;)
        {
            seen = Looks;
            await Task.Delay(1000, TestContext.Current.CancellationToken);
        }

        Interlocked.Exchange(ref _looks, 0);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal))
        {
            _updates.Enqueue(command.CommandText);
        }
        else if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
            && (command.CommandText.Contains("boards.outbox", StringComparison.Ordinal) || command.CommandText.Contains("boards.jobs", StringComparison.Ordinal)))
        {
            Interlocked.Increment(ref _looks);
        }

        return new(result);
    }
}
