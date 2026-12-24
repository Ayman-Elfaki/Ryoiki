using System.Collections.Concurrent;
using System.Data.Common;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Changing one's mind about work that is already waiting, and work that must not run twice or too late.</summary>
public sealed class SchedulingTests(Postgres postgres)
{
    private static readonly DateTimeOffset _start = ShopApp.Start;

    private readonly FakeTimeProvider _clock = new(_start);
    private readonly ConcurrentQueue<string> _ran = new();

    private Func<string, int, Task<Result>> _answer = (_, _) => Task.FromResult(Result.Ok);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _clock.GetUtcNow();

    [Fact]
    public async Task A_cancelled_job_does_not_run_and_says_so()
    {
        await using var app = await Start();
        var (mine, other) = (BoardId.New(), BoardId.New());
        await app.Enqueue(jobs =>
        {
            Call.Enqueue(jobs, new(mine, 1), Now.AddDays(1));
            Call.Enqueue(jobs, new(mine, 2), Now.AddDays(2));
            Call.Enqueue(jobs, new(other, 3), Now.AddDays(1));
        });

        await app.Enqueue(jobs => Call.Cancel(jobs, mine));
        Assert.Equal(["1 cancelled Cancelled.", "2 cancelled Cancelled.", "3 waiting"], await Jobs(app));

        await Pass(app, TimeSpan.FromDays(3));
        Assert.Equal(["call 3"], _ran);
    }

    [Fact]
    public async Task Whoever_cancels_can_queue_another_at_once()
    {
        await using var app = await Start();
        var board = await app.Open("board");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 9), Now));

        Assert.True((await CallAgain(app, new(board, "changed", Now.AddHours(1)))).Succeeded);
        await Pass(app, TimeSpan.FromHours(1));
        Assert.Equal(["call 1"], _ran);
    }

    [Fact]
    public async Task A_rejected_decision_cancels_nothing()
    {
        await using var app = await Start();
        var board = await app.Open("board");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 9), Now));

        await app.In(async services =>
        {
            Assert.False((await services.GetRequiredService<CallAgain.Handler>().Handle(new(board, "", Now), Token)).Succeeded);

            // The same scope goes on with something else.
            return await services.GetRequiredService<AddCard.Handler>().Handle(new(board, "else"), Token);
        });
        Assert.Equal(["else"], await app.Cards(board));
        await app.RunDueWork();
        Assert.Equal(["call 9"], _ran);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_conflict_cancels_nothing(bool inTransaction)
    {
        await using var app = await Start();
        var id = await app.Open("board");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(id, 9), Now));

        var result = await app.In(async services =>
        {
            var (store, db) = (services.GetRequiredService<IAggregateStore<Board, BoardId>>(), services.GetRequiredService<BoardsDb>());
            await using var transaction = inTransaction ? await db.Database.BeginTransactionAsync(Token) : null;
            var board = Assert.IsType<Board.Open>(await store.Find(id, Token));
            await app.Commit(async (other, _) => other.Update(Assert.IsType<Board.Open>(await other.Find(id, Token)).Add("theirs")));

            store.Update(board.Add("mine"));
            Call.Cancel(services.GetRequiredKeyedService<IJobScheduler>("boards"), id);
            var committed = await ((IUnitOfWork)db).Commit(Token);
            await (transaction?.CommitAsync(Token) ?? Task.CompletedTask);
            return committed;
        });
        Assert.IsType<Error.Conflict>(Error(result));
        await app.RunDueWork();
        Assert.Equal(["call 9"], _ran);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_a_transaction_of_the_caller_it_is_cancelled_with_everything_else(bool commits)
    {
        await using var app = await Start();
        var id = BoardId.New();
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(id, 9), Now));
        await app.In(async services =>
        {
            var db = services.GetRequiredService<BoardsDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(Token);
            Call.Cancel(services.GetRequiredKeyedService<IJobScheduler>("boards"), id);
            Assert.True((await ((IUnitOfWork)db).Commit(Token)).Succeeded);
            await (commits ? transaction.CommitAsync(Token) : transaction.RollbackAsync(Token));
            return true;
        });
        await app.RunDueWork();
        Assert.Equal(commits ? [] : ["call 9"], _ran);
    }

    /// <summary>What was queued before the call goes, what is queued after it stays.</summary>
    [Fact]
    public async Task Decisions_that_commit_one_by_one_keep_the_order_of_what_they_queue_and_cancel()
    {
        await using var app = await Start();
        var board = await app.Open("many");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 9), Now));

        await app.In(services => services.GetRequiredService<CallAllAgain.Handler>().Handle(new("many", Now), Token));
        Assert.Equal(["called"], await app.Cards(board));
        await app.RunDueWork();
        Assert.Equal(["call 2"], _ran);
    }

    [Fact]
    public async Task A_job_can_be_moved_to_another_time()
    {
        await using var app = await Start();
        var (later, sooner) = (BoardId.New(), BoardId.New());
        await app.Enqueue(jobs =>
        {
            Call.Enqueue(jobs, new(later, 1), Now);
            Call.Enqueue(jobs, new(sooner, 2), Now.AddDays(9));
        });

        await app.Enqueue(jobs =>
        {
            Call.Reschedule(jobs, later, Now.AddDays(1));
            Call.Reschedule(jobs, sooner, Now);
            Call.Reschedule(jobs, BoardId.New(), Now);

            // Not saved yet, but it counts as well.
            Call.Enqueue(jobs, new(sooner, 3), Now.AddDays(9));
            Call.Reschedule(jobs, sooner, Now);
        });
        await app.RunDueWork();
        Assert.Equal(["call 2", "call 3"], _ran.Order());

        await Pass(app, TimeSpan.FromDays(1));
        Assert.Equal(["call 1", "call 2", "call 3"], _ran.Order());
    }

    [Fact]
    public async Task A_job_that_is_moved_gets_all_its_attempts_again()
    {
        await using var app = await Start(options => options.MaxAttempts = 2);
        _answer = (_, _) => Fail();
        var board = BoardId.New();
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 1), Now));
        await app.RunDueWork();

        await app.Enqueue(jobs => Call.Reschedule(jobs, board, Now));
        await app.RunDueWork();
        Assert.Equal(["1 waiting ping.else"], (await Jobs(app)).Select(job => job[..19]));

        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["1 dead ping.else"], (await Jobs(app)).Select(job => job[..16]));
        Assert.Equal(3, _ran.Count);
    }

    [Fact]
    public async Task A_job_that_waits_for_another_attempt_can_be_cancelled_and_a_dead_one_stays()
    {
        await using var app = await Start(options => options.MaxAttempts = 2);
        _answer = (_, _) => Fail();
        var board = BoardId.New();
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 1), Now));
        await app.RunDueWork();
        await Pass(app, TimeSpan.FromMinutes(10));
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 2), Now));
        await app.RunDueWork();

        await app.Enqueue(jobs => Call.Cancel(jobs, board));
        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["call 1", "call 1", "call 2"], _ran);
        Assert.Equal(["1 dead", "2 cancelled"], (await Jobs(app)).Select(job => string.Join(' ', job.Split(' ')[..2])));
    }

    /// <summary>A worker takes several at once, but that does not mean that it has started them.</summary>
    [Fact]
    public async Task What_a_worker_has_taken_can_be_cancelled_until_it_starts()
    {
        await using var app = await Start();
        var (first, second) = (BoardId.New(), BoardId.New());
        _answer = async (_, number) =>
        {
            if (number == 1)
            {
                Assert.Equal(2L, await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE lease_token IS NOT NULL"));
                await app.Enqueue(jobs =>
                {
                    Call.Cancel(jobs, first);
                    Call.Cancel(jobs, second);
                });
            }

            return Result.Ok;
        };
        await app.Enqueue(jobs =>
        {
            Call.Enqueue(jobs, new(first, 1), Now);
            Call.Enqueue(jobs, new(second, 2), Now);
        });
        await app.RunDueWork();

        // The first one was running, so it was too late for that.
        Assert.Equal(["call 1"], _ran);
        Assert.Equal(["1 done", "2 cancelled Cancelled."], await Jobs(app));
    }

    [Fact]
    public async Task Either_a_job_runs_or_it_was_cancelled()
    {
        await using var app = await Start(options =>
        {
            options.Enabled = true;
            options.PollInterval = TimeSpan.FromMilliseconds(5);
            options.BatchSize = 3;
        }, TimeProvider.System);
        await app.Start();
        try
        {
            // The worker goes through them in order while they are cancelled in any other, so they meet somewhere in the middle.
            var boards = Enumerable.Range(0, 60).Select(_ => BoardId.New()).ToArray();
            await app.Enqueue(jobs =>
            {
                foreach (var (number, board) in boards.Index())
                {
                    Call.Enqueue(jobs, new(board, number), DateTimeOffset.UtcNow);
                }
            });
            new Random(1).Shuffle(boards);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            while (_ran.IsEmpty)
            {
                await Task.Delay(1, limit.Token);
            }

            await Parallel.ForEachAsync(boards, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = Token }, async (board, _) =>
                await app.Enqueue(jobs => Call.Cancel(jobs, board)));
            while (await app.Scalar<long>("SELECT count(*) FROM boards.jobs WHERE done_at IS NULL") > 0)
            {
                await Task.Delay(20, limit.Token);
            }
        }
        finally
        {
            await app.Stop();
        }

        var cancelled = (await Jobs(app)).Where(job => job.Contains(" cancelled ", StringComparison.Ordinal)).Select(job => $"call {job.Split(' ')[0]}").ToList();
        Assert.NotEmpty(cancelled);
        Assert.NotEmpty(_ran);
        Assert.Empty(cancelled.Intersect(_ran));
        Assert.Equal(60, cancelled.Count + _ran.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_is_not_lost_or_repeated_when_the_answer_to_the_commit_is(bool saves)
    {
        var faults = new LostAnswer();
        await using var app = await Start(options: options => options.AddInterceptors(faults), retries: true);
        var board = await app.Open("board");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 1), Now));

        faults.LoseNext = true;
        var result = await app.Commit(async (store, services) =>
        {
            var jobs = services.GetRequiredKeyedService<IJobScheduler>("boards");
            Call.Cancel(jobs, board);
            Call.Enqueue(jobs, new(board, 2), Now);
            return saves ? store.Update(Assert.IsType<Board.Open>(await store.Find(board, Token)).Add("once")) : board;
        });
        Assert.False(faults.LoseNext);
        Assert.True(result.Succeeded, $"{result}");
        Assert.Equal(["1 cancelled Cancelled.", "2 waiting"], await Jobs(app));
        Assert.Equal(saves ? ["once"] : [], await app.Cards(board));
    }

    /// <summary>Nothing of it is there, so everything has to be saved again.</summary>
    [Fact]
    public async Task Cancelling_is_tried_again_when_the_connection_breaks_before_the_commit()
    {
        var faults = new LostAnswer();
        await using var app = await Start(options: options => options.AddInterceptors(faults), retries: true);
        var board = await app.Open("board");
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(board, 1), Now));

        faults.BreakNext = true;
        var result = await app.Commit(async (store, services) =>
        {
            Call.Cancel(services.GetRequiredKeyedService<IJobScheduler>("boards"), board);
            return store.Update(Assert.IsType<Board.Open>(await store.Find(board, Token)).Add("once"));
        });
        Assert.False(faults.BreakNext);
        Assert.True(result.Succeeded, $"{result}");
        Assert.Equal(["1 cancelled Cancelled."], await Jobs(app));
        Assert.Equal(["once"], await app.Cards(board));
    }

    [Fact]
    public async Task Of_unique_jobs_only_the_one_that_was_queued_last_runs()
    {
        await using var app = await Start();
        await Queue(app, "news", 1, Now.AddHours(1));
        await Queue(app, "news", 2, Now.AddHours(2));
        await Queue(app, "sport", 3, Now.AddHours(1));
        var work = await app.Services.Track(() => PassOnly(TimeSpan.FromHours(3)), cancellationToken: Token);

        Assert.Equal(["digest 2", "digest 3"], _ran.Order());
        Assert.Equal(["1 replaced", "2 done", "3 done"], (await Jobs(app)).Select(job => string.Join(' ', job.Split(' ')[..2])));
        Assert.Empty(work.Failures);
    }

    /// <summary>Even when nobody can see any more that there was a newer one.</summary>
    [Fact]
    public async Task An_older_one_does_not_run_after_the_newer_one_has()
    {
        await using var app = await Start(options => options.KeepDone = TimeSpan.FromHours(1));
        await Queue(app, "news", 1, Now.AddDays(9));
        await Queue(app, "news", 2, Now);
        await app.RunDueWork();
        await Pass(app, TimeSpan.FromHours(2));
        await Pass(app, TimeSpan.FromDays(9));
        Assert.Equal(["digest 2"], _ran);
    }

    [Fact]
    public async Task An_older_one_that_failed_is_not_tried_again_when_there_is_a_newer_one()
    {
        await using var app = await Start();
        _answer = (_, number) => number == 1 ? Fail() : Task.FromResult(Result.Ok);
        await Queue(app, "news", 1, Now);
        await app.RunDueWork();
        await Queue(app, "news", 2, Now.AddHours(1));
        await Pass(app, TimeSpan.FromMinutes(1));
        await Pass(app, TimeSpan.FromHours(1));
        Assert.Equal(["digest 1", "digest 2"], _ran);
    }

    [Fact]
    public async Task A_job_does_not_run_again_within_the_time_that_it_says()
    {
        await using var app = await Start();
        var (board, other) = (await app.Open("board"), await app.Open("other"));
        await Stamp(app, board, 1);
        await Stamp(app, board, 2);
        await Stamp(app, other, 3);
        _clock.Advance(TimeSpan.FromMinutes(59));
        await Stamp(app, board, 4);
        Assert.Equal(["stamp 1"], await app.Cards(board));

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Stamp(app, board, 5);
        Assert.Equal(["stamp 1", "stamp 5"], await app.Cards(board));
        Assert.Equal(["stamp 3"], await app.Cards(other));
        Assert.Equal(["2 repeated", "4 repeated"], (await Jobs(app)).Where(job => job.Contains("repeated", StringComparison.Ordinal))
            .Select(job => string.Join(' ', job.Split(' ')[..2])));
    }

    [Fact]
    public async Task A_run_that_fails_does_not_count_as_one()
    {
        // Given up at once, because until then it would hold back the other one.
        await using var app = await Start(options => options.MaxAttempts = 1);
        _answer = (_, number) => number == 1 ? Fail() : Task.FromResult(Result.Ok);
        var board = await app.Open("board");
        await Stamp(app, board, 1);
        await Stamp(app, board, 2);
        Assert.Equal(["stamp 2"], await app.Cards(board));
    }

    /// <summary>Both find that nobody has run it yet.</summary>
    [Fact]
    public async Task Of_two_at_the_same_moment_only_one_has_an_effect()
    {
        await using var app = await Start();
        var board = await app.Open("board");
        var (waiting, met) = (2, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _answer = async (_, _) =>
        {
            if (Interlocked.Decrement(ref waiting) == 0)
            {
                met.SetResult();
            }

            await met.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
            return Result.Ok;
        };

        var ends = await Task.WhenAll(app.RunJob("stamp", new StampBoard.Args(board, 1)), app.RunJob("stamp", new StampBoard.Args(board, 1)));
        Assert.Single(await app.Cards(board));

        // The other one either lost the race for the board, and is tried again, or for the proof.
        Assert.Single(ends, end => end is Delivery.Done { Skipped: null });
        await Stamp(app, board, 2);
        Assert.Single(await app.Cards(board));
    }

    [Fact]
    public async Task What_comes_too_late_does_not_start()
    {
        await using var app = await Start();
        await Offer(app, 1);
        await Offer(app, 2, Now.AddMinutes(1));
        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["offer 2"], _ran);
        Assert.StartsWith("1 expired It was too late", (await Jobs(app))[0]);
        Assert.Equal(0L, await app.Scalar<long>("SELECT count(*) FROM boards.outbox"));
    }

    [Fact]
    public async Task What_failed_until_it_was_too_late_is_given_up()
    {
        await using var app = await Start();
        _answer = (_, _) => throw new InvalidOperationException("Down.");
        await Offer(app, 1);
        await app.RunDueWork();
        await Pass(app, TimeSpan.FromMinutes(10));
        Assert.Equal(["offer 1"], _ran);

        // It says what was wrong and not only that time was up.
        var dead = Assert.Single((await Dead(app).Groups(new(), Token)).TryGetValue(out IReadOnlyList<DeadGroup>? groups) ? groups : []);
        Assert.StartsWith("InvalidOperationException at ", dead.Kind);
        Assert.Contains("\"Code\":\"InvalidOperationException\"", await app.Scalar<string>("SELECT payload FROM boards.outbox"));

        // Whoever tries it again does not mean ten minutes ago.
        _answer = (_, _) => Task.FromResult(Result.Ok);
        Assert.True((await Dead(app).Retry(new DeadFilter { Name = "offer" }, Token)).Succeeded);
        await app.RunDueWork();
        Assert.Equal(["offer 1", "offer 1"], _ran);
    }

    [Fact]
    public async Task Corrected_arguments_can_be_about_something_else()
    {
        await using var app = await Start(options => options.MaxAttempts = 1);
        _answer = (_, _) => Fail();
        var (wrong, right) = (BoardId.New(), BoardId.New());
        await app.Enqueue(jobs => Call.Enqueue(jobs, new(wrong, 1), Now));
        await app.RunDueWork();
        Assert.True((await Dead(app).List(new(), cancellationToken: Token)).TryGetValue(out Page<DeadItem>? page));

        Assert.True((await Dead(app).Retry(page.Items[0].Id, $$"""{ "Board": "{{right}}", "Number": 2 }""", Token)).Succeeded);
        await app.Enqueue(jobs => Call.Cancel(jobs, wrong));
        Assert.Equal(["2 waiting"], await Jobs(app));
        await app.Enqueue(jobs => Call.Cancel(jobs, right));
        Assert.Equal(["2 cancelled Cancelled."], await Jobs(app));
    }

    private Task<BoardApp> Start(
        Action<WorkerOptions>? workers = null, TimeProvider? clock = null, Action<DbContextOptionsBuilder>? options = null, bool retries = false) =>
        BoardApp.Start(
            postgres, workers: workers, clock: clock ?? _clock, options: options, database: retries ? npgsql => npgsql.EnableRetryOnFailure() : null,
            ping: new((by, number) =>
            {
                _ran.Enqueue($"{by} {number}");
                return _answer(by, number);
            }));

    private static Task<Result> Fail() => Task.FromResult<Result>(new DomainError("ping.else", "No."));

    private Task PassOnly(TimeSpan time)
    {
        _clock.Advance(time);
        return Task.CompletedTask;
    }

    private async Task Pass(BoardApp app, TimeSpan time)
    {
        _clock.Advance(time);
        await app.RunDueWork();
    }

    /// <summary>A little later than the last one, because the order counts.</summary>
    private async Task Queue(BoardApp app, string topic, int number, DateTimeOffset due)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await app.Enqueue(jobs => Digest.Enqueue(jobs, new(topic, number), due));
    }

    private async Task Stamp(BoardApp app, BoardId board, int number)
    {
        await app.Enqueue(jobs => StampBoard.Enqueue(jobs, new(board, number), Now));
        await app.RunDueWork();
    }

    private Task Offer(BoardApp app, int number, DateTimeOffset? due = null) => app.Enqueue(jobs => Boards.Offer.Enqueue(jobs, new(number), due ?? Now));

    private static Task<Result<Success>> CallAgain(BoardApp app, CallAgain.Command command) =>
        app.In(services => services.GetRequiredService<CallAgain.Handler>().Handle(command, Token));

    private static IDeadWork Dead(BoardApp app) => app.Services.GetServices<IDeadWork>().Single(work => work.Type == WorkType.Job);

    private static Error Error(Result result) => result.TryGetValue(out Error? error) ? error : throw new InvalidOperationException("It succeeded.");

    /// <summary>The number of each job, its state or why it was skipped, and its failure.</summary>
    private static async Task<string[]> Jobs(BoardApp app) => (await app.Scalar<string>("""
        SELECT string_agg(concat_ws(' ', args::json->>'Number',
            CASE WHEN dead_at IS NOT NULL THEN 'dead' WHEN done_at IS NULL THEN 'waiting' ELSE coalesce(failure_kind, 'done') END,
            CASE WHEN done_at IS NULL THEN failure_kind END, failure), E'\n' ORDER BY (args::json->>'Number')::int) FROM boards.jobs
        """)).Split('\n');

    /// <summary>A commit that worked although it looks as if it had not, or the other way round.</summary>
    private sealed class LostAnswer : DbTransactionInterceptor
    {
        public bool LoseNext { get; set; }

        public bool BreakNext { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            LoseNext ? Fail(LoseNext = false) : Task.CompletedTask;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            BreakNext ? new(Fail(BreakNext = false).ContinueWith(_ => result, TaskContinuationOptions.OnlyOnRanToCompletion)) : new(result);

        private static Task Fail(bool _) => throw new NpgsqlException("The answer never came.", new TimeoutException());
    }
}
