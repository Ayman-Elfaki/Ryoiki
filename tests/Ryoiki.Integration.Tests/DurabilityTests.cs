using System.Data.Common;
using System.Diagnostics;
using Boards;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

/// <summary>What is left when the database, a host or the network fails at the worst moment.</summary>
public sealed class DurabilityTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_event_whose_commit_was_applied_but_reported_as_failed_is_handled_once(bool retries)
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(faults), database: retries ? npgsql => npgsql.EnableRetryOnFailure() : null);
        var set = Set(TimerId.New());

        faults.LoseNextCommit = true;
        await Deliver(app, set);
        Assert.False(faults.LoseNextCommit);
        Assert.IsType<Delivery.Done>(await Deliver(app, set));
        Assert.Equal((1L, 1L), await Timers(app));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task A_decision_whose_commit_was_applied_but_reported_as_failed_is_no_conflict(bool isNew, bool raises)
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(faults), database: npgsql => npgsql.EnableRetryOnFailure());
        var id = isNew ? BoardId.New() : await app.Open("board");

        faults.LoseNextCommit = true;
        var result = await app.In(async services =>
        {
            var (store, unitOfWork) = (services.GetRequiredService<IAggregateStore<Board, BoardId>>(), services.GetRequiredKeyedService<IUnitOfWork>("boards"));
            if (raises)
            {
                Remind.Enqueue(services.GetRequiredKeyedService<IJobScheduler>("boards"), new("it"), DateTimeOffset.UtcNow);
            }

            Assert.True((isNew
                ? store.Add(Board.Start(id, "board", Column.Create(Card.Create("once"))))
                : store.Update(Assert.IsType<Board.Open>(await store.Find(id, Token)).Add("once"))).Succeeded);
            var first = await unitOfWork.Commit(Token);
            Assert.False(faults.LoseNextCommit);

            // The same unit of work goes on from what was saved.
            Assert.True(store.Update(Assert.IsType<Board.Open>(await store.Find(id, Token)).Add("then")).Succeeded);
            Assert.True((await unitOfWork.Commit(Token)).Succeeded);
            return first;
        });
        Assert.True(result.Succeeded, $"{result}");
        Assert.Equal(["once", "then"], await app.Cards(id));
        Assert.Equal(raises ? 1L : 0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs"));
    }

    [Fact]
    public async Task A_change_by_someone_else_stays_a_conflict_when_commits_are_retried()
    {
        await using var app = await BoardApp.Start(postgres, database: npgsql => npgsql.EnableRetryOnFailure());
        var id = await app.Open("board");
        var result = await app.Commit(async (store, _) =>
        {
            var board = Assert.IsType<Board.Open>(await store.Find(id, Token));
            Assert.True((await app.Commit(async (other, _) => other.Update(Assert.IsType<Board.Open>(await other.Find(id, Token)).Add("theirs")))).Succeeded);
            return store.Update(board.Add("mine"));
        });
        Assert.True(result.TryGetValue(out Error? error));
        Assert.IsType<Error.Conflict>(error);
        Assert.Equal(["theirs"], await app.Cards(id));
    }

    [Fact]
    public async Task What_proves_a_commit_is_deleted_once_nobody_can_ask_for_it()
    {
        const string proofs = "SELECT count(*) FROM boards.work_keys";
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var app = await BoardApp.Start(postgres, database: npgsql => npgsql.EnableRetryOnFailure(), clock: clock);
        await app.Open("board");
        await app.RunDueWork();
        Assert.Equal(1L, await app.Scalar<long>(proofs));

        clock.Advance(TimeSpan.FromHours(2));
        await app.RunDueWork();
        Assert.Equal(0L, await app.Scalar<long>(proofs));
    }

    /// <summary>It is asked whether it succeeded before it tells others that it gave up.</summary>
    [Fact]
    public async Task A_handler_whose_last_commit_was_applied_but_reported_as_failed_has_not_given_up()
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(faults), workers: options => options.MaxAttempts = 1,
            ping: new((by, _) =>
            {
                faults.LoseNextCommit = by == "echo";
                return Result.Ok;
            }));
        await app.Commit((store, _) => Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "ping").Then(board => board.Ping(1)))));
        await app.RunDueWork();

        Assert.False(faults.LoseNextCommit);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NOT NULL AND failure IS NULL"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs"));
    }

    /// <summary>The second try finds that the job is not its own any more, and adds nothing.</summary>
    [Fact]
    public async Task A_job_whose_end_was_saved_but_reported_as_failed_tells_the_others_once()
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(
            postgres, options: options => options.AddInterceptors(faults), database: npgsql => npgsql.EnableRetryOnFailure(),
            ping: new((_, _) =>
            {
                faults.LoseNextCommit = true;
                return new DomainError("ping.refused", "No.");
            }));
        await app.Enqueue(jobs => Ping.Enqueue(jobs, new(1), DateTimeOffset.UtcNow));
        await app.RunDueWork();

        Assert.False(faults.LoseNextCommit);
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL AND lease_token IS NULL"));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox"));
    }

    [Fact]
    public async Task More_work_than_one_batch_is_drained()
    {
        await using var app = await BoardApp.Start(postgres, workers: options => options.BatchSize = 10);
        await app.Enqueue(jobs =>
        {
            for (var i = 0; i < 45; i++)
            {
                Remind.Enqueue(jobs, new($"{i}"), DateTimeOffset.UtcNow);
            }
        });

        Assert.Equal(45, await app.RunDueWork());
        Assert.Equal(45L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL AND attempts = 1"));
    }

    [Fact]
    public async Task Work_behind_a_whole_batch_that_fails_still_runs()
    {
        await using var app = await BoardApp.Start(postgres, workers: options => options.BatchSize = 10);
        var now = DateTimeOffset.UtcNow;
        await app.Enqueue(jobs =>
        {
            for (var i = 0; i < 25; i++)
            {
                jobs.Enqueue("unknown", null, now.AddMinutes(-1));
            }

            Remind.Enqueue(jobs, new("it"), now);
        });

        await app.RunDueWork();
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL AND name = 'remind'"));
        Assert.Equal(25L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NULL AND dead_at IS NULL AND failure IS NOT NULL"));
    }

    /// <summary>As after a lease that ended too early. Both have looked for the proof before either has left one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_event_that_two_workers_handle_at_once_counts_once(bool isRunning)
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(postgres, options: options => options.AddInterceptors(faults));
        var timer = TimerId.New();
        if (isRunning)
        {
            Assert.IsType<Delivery.Done>(await Deliver(app, Set(timer)));
        }

        var again = Set(timer);
        faults.Meet(2);
        var outcomes = await Task.WhenAll(Deliver(app, again), Deliver(app, again));
        Assert.Single(outcomes, outcome => outcome is Delivery.Done);
        Assert.Single(outcomes, outcome => outcome is Delivery.Retry);

        Assert.IsType<Delivery.Done>(await Deliver(app, again));
        var times = isRunning ? 2L : 1L;
        Assert.Equal((times, times), await Timers(app));
    }

    [Fact]
    public async Task Work_whose_outcome_cannot_be_written_is_given_up_after_its_lease_without_running_again()
    {
        var runs = 0;
        var faults = new Faults();
        var clock = new FakeTimeProvider(ShopApp.Start);
        await using var app = await BoardApp.Start(
            postgres,
            options: options => options.AddInterceptors(faults),
            clock: clock,
            workers: options => options.Queue("slow", queue => queue.MaxAttempts = 1),
            hold: new((_, _) =>
            {
                runs++;
                faults.FailNext("SET done_at");
                throw new InvalidOperationException("Broken.");
            }));
        await app.Enqueue(jobs => Hold.Enqueue(jobs, new(1), ShopApp.Start));

        await Assert.ThrowsAnyAsync<DbException>(app.RunDueWork);
        Assert.Equal(0, await app.RunDueWork());
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE dead_at IS NOT NULL"));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await app.RunDueWork());
        Assert.Contains("never ended", await app.Scalar<string>("SELECT failure FROM boards.jobs WHERE dead_at IS NOT NULL"), StringComparison.Ordinal);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_host_that_was_paused_does_not_overwrite_what_its_successor_did()
    {
        var (started, resumed) = (new TaskCompletionSource(), new TaskCompletionSource());
        var runs = 0;
        var clock = new FakeTimeProvider(ShopApp.Start);
        await using var app = await BoardApp.Start(postgres, clock: clock, hold: new(async (_, _) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                started.SetResult();
                await resumed.Task;
                throw new InvalidOperationException("Too late.");
            }
        }));
        await app.Enqueue(jobs => Hold.Enqueue(jobs, new(1), ShopApp.Start));

        var paused = app.RunDueWork();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await app.RunDueWork());

        resumed.SetResult();
        await paused;
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL AND failure IS NULL AND attempts = 2"));
    }

    [Fact]
    public async Task Workers_that_lose_a_deadlock_while_they_claim_try_again()
    {
        var faults = new Faults();
        await using var app = await BoardApp.Start(postgres, options: options => options.AddInterceptors(faults), workers: Fast);
        await app.Enqueue(jobs => Remind.Enqueue(jobs, new("it"), DateTimeOffset.UtcNow));

        faults.FailNext("SET lease_token");
        await app.Start();
        await Eventually(async () => await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NOT NULL AND attempts = 1") == 1);
        Assert.Equal(1, faults.Failed);
        await app.Stop();
    }

    [Fact]
    public async Task A_host_stops_although_its_database_is_gone()
    {
        var started = new TaskCompletionSource();
        var faults = new Faults();
        await using var app = await BoardApp.Start(
            postgres,
            options: options => options.AddInterceptors(faults),
            workers: Fast,
            hold: new((_, token) =>
            {
                started.SetResult();
                return Task.Delay(Timeout.Infinite, token);
            }));
        await app.Start();
        await app.Enqueue(jobs => Hold.Enqueue(jobs, new(1), DateTimeOffset.UtcNow));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);

        faults.IsGone = true;
        await app.Stop().WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.True(faults.Failed > 0);
    }

    /// <summary>
    /// Two hosts work while their connections are cut at random moments, also in the middle of a commit, and one of them is
    /// replaced. Handlers run any number of times, but what they do to the database is there once.
    /// </summary>
    [Fact]
    public async Task Every_effect_is_there_once_however_often_connections_break()
    {
        const int orders = 12;
        var database = await postgres.CreateDatabase();
        await using (var seed = new ShopApp(database, new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-1))))
        {
            var client = seed.For(Guid.NewGuid());
            for (var i = 0; i < orders; i++)
            {
                (await client.Pay(await client.OpenAndPlace())).EnsureSuccessStatusCode();
            }
        }

        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(database) { Pooling = false }.ConnectionString);
        await admin.OpenAsync(Token);
        await using var one = Host();
        var other = Host();
        _ = (one.Services, other.Services);

        // Always the same moments, as far as the machine allows.
        var random = new Random(5410);
        var time = Stopwatch.StartNew();
        var isReplaced = false;
        long cut = 0;
        while (time.Elapsed < TimeSpan.FromSeconds(4))
        {
            cut += await Admin<long>(
                $"""
                SELECT count(pg_terminate_backend(pid)) FROM (
                    SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
                    ORDER BY pid OFFSET {random.Next(6)} LIMIT 2) AS victims
                """);
            await Task.Delay(random.Next(5, 40), Token);
            if (!isReplaced && time.Elapsed > TimeSpan.FromSeconds(2))
            {
                isReplaced = true;
                await other.DisposeAsync();
                other = Host();
                _ = other.Services;
            }
        }

        const string open = "SELECT (SELECT count(*) FROM orders.outbox WHERE done_at IS NULL) + (SELECT count(*) FROM billing.outbox WHERE done_at IS NULL)";
        await Eventually(async () => await Admin<long>(open) == 0);
        await other.DisposeAsync();

        Assert.True(cut > 20, $"Only {cut} connections were cut.");
        Assert.Equal((long)orders, await Admin<long>("SELECT count(*) FROM orders.fulfilments WHERE state = 'Completed'"));
        Assert.Equal((long)orders, await Admin<long>("SELECT count(*) FROM orders.fulfilments"));
        Assert.Equal(2L * orders, await Admin<long>("SELECT count(*) FROM orders.fulfilment_history"));
        Assert.Equal((long)orders, await Admin<long>("SELECT count(*) FROM orders.jobs WHERE name = 'send-receipt'"));

        ShopApp Host() => new(database, workers: options =>
        {
            Fast(options);
            options.RetryDelay = _ => TimeSpan.FromMilliseconds(100);
            options.LeaseDuration = TimeSpan.FromSeconds(1);
            options.MaxAttempts = 1000;
        });

        async Task<T> Admin<T>(string sql)
        {
            await using var command = new NpgsqlCommand(sql, admin);
            return (T)(await command.ExecuteScalarAsync(Token))!;
        }
    }

    private static void Fast(WorkerOptions options)
    {
        options.Enabled = true;
        options.PollInterval = TimeSpan.FromMilliseconds(100);
    }

    private static EventEnvelope Set(TimerId timer) =>
        new(Guid.CreateVersion7(), "boards.timer_set", 1, $$"""{"TimerId":"{{timer}}"}""", DateTimeOffset.UtcNow);

    private static Task<Delivery> Deliver(BoardApp app, EventEnvelope envelope) =>
        app.In(services => services.GetRequiredService<IEventTransport>().Publish(envelope, Token));

    /// <summary>How often the timers were set, as they say and as their version says.</summary>
    private static async Task<(long, long)> Timers(BoardApp app) =>
        (await app.Scalar<long>("SELECT sum(times) FROM boards.timers"), (long)await app.Scalar<decimal>("SELECT sum(version) FROM boards.timers"));

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            await Task.Delay(20, limit.Token);
        }
    }

    /// <summary>Fails what it is told to, on the way to the database or on the way back.</summary>
    internal sealed class Faults : DbCommandInterceptor, IDbTransactionInterceptor, ISaveChangesInterceptor
    {
        private volatile string? _next;
        private TaskCompletionSource? _met;
        private int _missing;
        private int _failed;

        public bool LoseNextCommit { get; set; }

        public bool IsGone { get; set; }

        public int Failed => _failed;

        /// <summary>Fails the next command with this text.</summary>
        public void FailNext(string text) => _next = text;

        /// <summary>Lets nobody save until this many want to.</summary>
        public void Meet(int count) => (_missing, _met) = (count, new(TaskCreationOptions.RunContinuationsAsynchronously));

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!LoseNextCommit)
            {
                return Task.CompletedTask;
            }

            LoseNextCommit = false;
            throw new NpgsqlException("The answer never came.", new TimeoutException());
        }

        public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_met is { } met)
            {
                if (Interlocked.Decrement(ref _missing) == 0)
                {
                    _met = null;
                    met.SetResult();
                }

                await met.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (IsGone || (_next is { } text && command.CommandText.Contains(text, StringComparison.Ordinal)))
            {
                _next = null;
                Interlocked.Increment(ref _failed);
                throw new PostgresException("Refused.", "ERROR", "ERROR", "40P01");
            }
        }
    }
}
