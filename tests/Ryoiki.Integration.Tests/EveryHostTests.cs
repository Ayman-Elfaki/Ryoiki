using System.Collections.Concurrent;
using System.Data.Common;
using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Handlers that run on each host and not only on one of them.</summary>
public sealed class EveryHostTests(Postgres postgres)
{
    private static readonly Result No = new DomainError("region.slow", "Not now.");

    private readonly Postgres _postgres = postgres;
    private readonly FakeTimeProvider _clock = new(ShopApp.Start);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_host_handles_an_event_once_and_one_of_them_does_what_has_to_happen_once()
    {
        const int count = 30;
        await using var north = await Host.Start(this, TimeProvider.System, works: true);
        await using var south = await Host.Start(this, TimeProvider.System, works: true, join: north);
        await using var east = await Host.Start(this, TimeProvider.System, works: true, join: north);
        Host[] hosts = [north, south, east];
        await Task.WhenAll(hosts.Select(host => host.App.Start()));

        await Parallel.ForEachAsync(Enumerable.Range(1, count), Token, async (number, _) => await hosts[number % 3].Tell(number));
        await Eventually(() => hosts.All(host => host.Forgotten.Count >= count && host.Shown.Count >= count) && hosts.Sum(host => host.Counted.Count) >= count);

        // Whatever came twice would have come by now, because all of them look again and again.
        await Task.Delay(1000, Token);
        await Task.WhenAll(hosts.Select(host => host.App.Stop()));
        Assert.All(hosts, host => Assert.Equal(Enumerable.Range(1, count), host.Forgotten.Order()));
        Assert.All(hosts, host => Assert.Equal(Enumerable.Range(1, count), host.Shown.Order()));
        Assert.Equal(Enumerable.Range(1, count), hosts.SelectMany(host => host.Counted).Order());
        Assert.Equal("boards.CountRegion", await north.App.Scalar<string>("SELECT string_agg(DISTINCT handler, ',') FROM boards.inbox"));
    }

    [Fact]
    public async Task A_host_that_could_not_look_for_hours_misses_nothing_and_sees_nothing_twice()
    {
        await using var north = await Host.Start(this);
        await using var south = await Host.Start(this, join: north);
        await south.Work();

        await Pass(TimeSpan.FromHours(1));
        await Pass(TimeSpan.FromHours(2));
        Assert.Equal([1, 2], north.Forgotten);
        Assert.Empty(south.Forgotten);

        await south.Work();
        await south.Work();
        _clock.Advance(TimeSpan.FromSeconds(30));
        await south.Work();
        Assert.Equal([1, 2], south.Forgotten);

        async Task Pass(TimeSpan time)
        {
            _clock.Advance(time);
            await north.Tell(north.Forgotten.Count + 1);
            await north.Work();
        }
    }

    [Fact]
    public async Task What_is_committed_long_after_it_was_raised_still_comes()
    {
        await using var north = await Host.Start(this);
        await north.Work();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await north.Work();

        await north.Tell(1);
        await north.App.Scalar<object>("UPDATE boards.outbox SET created_at = created_at - interval '4 minutes'");
        await north.Work();
        Assert.Equal([1], north.Forgotten);
    }

    [Fact]
    public async Task A_new_host_does_not_begin_with_what_is_long_over()
    {
        await using var north = await Host.Start(this);
        await north.Tell(1);
        await north.Work();
        _clock.Advance(TimeSpan.FromHours(1));
        await north.Tell(2);
        await north.Work();

        // Its clock can be ahead of that of others, so it also gets what has just happened.
        await using var south = await Host.Start(this, join: north);
        await north.Tell(3);
        await south.Work();
        Assert.Equal([2, 3], south.Forgotten);
    }

    [Fact]
    public async Task A_look_that_fails_is_repeated_as_a_whole()
    {
        var broken = new Broken();
        await using var north = await Host.Start(this, options: options => options.AddInterceptors(broken));
        await north.Tell(1);
        broken.Fails = true;
        await Assert.ThrowsAnyAsync<Exception>(north.Work);
        Assert.False(broken.Fails);
        Assert.Empty(north.Forgotten);
        await north.Work();
        Assert.Equal([1], north.Forgotten);
    }

    [Fact]
    public async Task What_fails_is_tried_again_on_that_host_only_and_holds_up_nothing_else()
    {
        var failures = 2;
        await using var north = await Host.Start(this, forget: (changed, _, _) => Task.FromResult(changed.Number == 1 && failures-- > 0 ? No : Result.Ok));
        await using var south = await Host.Start(this, join: north);
        await north.Tell(1);
        await north.Tell(2);
        await north.Work();
        await south.Work();
        Assert.Equal([1, 2], north.Forgotten);
        Assert.Equal([1, 2], north.Shown);
        Assert.Equal(1L, await north.App.Scalar<long>("SELECT count(DISTINCT done_at) FROM boards.outbox WHERE done_at IS NOT NULL"));

        await north.App.Services.RunUntil(_clock.GetUtcNow().AddMinutes(10), _clock.SetUtcNow, Token);
        await south.Work();
        Assert.Equal([1, 2, 1, 1], north.Forgotten);
        Assert.Equal([1, 2], south.Forgotten);
        Assert.Equal([1, 2], north.Shown);
    }

    [Fact]
    public async Task A_host_gives_up_when_its_attempts_have_run_out_and_nothing_is_dead()
    {
        await using var north = await Host.Start(this, forget: (_, _, _) => throw new InvalidOperationException("Never."), workers: options => options.MaxAttempts = 3);
        await north.Tell(1);
        await north.App.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal([1, 1, 1], north.Forgotten);
        Assert.Contains(north.Log, line => line.StartsWith("Error: boards.ForgetRegion gave up boards.region-changed", StringComparison.Ordinal));
        Assert.Equal(0L, await north.App.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE dead_at IS NOT NULL OR done_at IS NULL"));
    }

    [Theory]
    [InlineData("region.unknown", 1)]
    [InlineData("region.closed", 1)]
    [InlineData("region.busy", 2)]
    public async Task The_rules_for_failures_apply(string code, int attempts)
    {
        var fails = true;
        await using var north = await Host.Start(this, forget: (_, _, _) => Task.FromResult(fails ? new DomainError(code, "Fails.") : Result.Ok));
        await north.Tell(1);
        await north.Work();
        fails = false;

        // A pause goes for everything that this handler has to do on this host.
        _clock.Advance(TimeSpan.FromMinutes(5));
        await north.Tell(2);
        await north.Work();
        Assert.Equal(attempts == 1 ? [1, 2] : [1], north.Forgotten);
        Assert.Equal([1, 2], north.Shown);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await north.Work();
        Assert.Equal(attempts == 1 ? [1, 2] : [1, 1, 2], north.Forgotten.Order().ToArray());
    }

    [Fact]
    public async Task One_that_hangs_is_stopped_and_does_not_keep_the_event_from_the_others()
    {
        await using var north = await Host.Start(
            this, TimeProvider.System, workers: options => options.LeaseDuration = TimeSpan.FromMilliseconds(300),
            forget: async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Result.Ok;
            });
        await north.Tell(1);
        var work = await north.App.Services.Track(() => Task.CompletedTask, allowFailures: true, Token);
        Assert.Empty(work.Attempts);
        Assert.Equal([1], north.Forgotten);
        Assert.Equal([1], north.Shown);
        Assert.Equal(0L, await north.App.Scalar<long>("SELECT count(*) FROM boards.outbox WHERE done_at IS NULL"));
    }

    [Fact]
    public async Task One_that_never_ends_holds_up_only_its_own_events()
    {
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var north = await Host.Start(
            this, TimeProvider.System, works: true, workers: options => options.LeaseDuration = TimeSpan.FromMilliseconds(300),
            forget: async (changed, _, _) =>
            {
                await (changed.Number == 1 ? end.Task : Task.CompletedTask);
                return Result.Ok;
            });
        await north.App.Start();
        await north.Tell(1);
        await Eventually(() => north.Forgotten.Count == 1);
        await north.Tell(2);
        await Eventually(() => north.Shown.Count == 2 && north.Counted.Count == 2);
        await Eventually(() => north.Log.Any(line => line.StartsWith("Warning: boards.ForgetRegion is asked to stop", StringComparison.Ordinal)));
        Assert.Equal([1], north.Forgotten);

        end.SetResult();
        await Eventually(() => north.Forgotten.Count == 2);
        await north.App.Stop();
        Assert.Equal([1, 2], north.Forgotten);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task A_host_without_workers_can_listen_as_well(bool works, bool? listens, bool expected)
    {
        await using var north = await Host.Start(this, TimeProvider.System, works, workers: options => options.EveryHost = listens);
        await north.App.Start();
        await north.Tell(1);
        if (expected)
        {
            await Eventually(() => north.Forgotten.Count == 1 && north.Shown.Count == 1);
        }
        else
        {
            await Task.Delay(1500, Token);
            Assert.Empty(north.Forgotten);
        }

        await north.App.Stop();
        Assert.Equal(!works && listens is null, north.Log.Any(line => line.StartsWith("Warning: The workers are off", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Events_must_stay_long_enough_for_every_host_to_find_them()
    {
        await using var north = await Host.Start(this, workers: options => options.KeepDone = TimeSpan.FromSeconds(59));
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(north.App.Start);
        Assert.Contains("boards.ForgetRegion runs on every host", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_version_is_left_alone()
    {
        await using var north = await Host.Start(this);
        await north.Tell(1);
        await north.App.Scalar<object>("UPDATE boards.outbox SET event_version = 7");
        await north.Work();
        await north.Work();
        Assert.Empty(north.Forgotten);
        Assert.Single(north.Log, line => line.StartsWith("Warning: On this host only other versions of boards.region-changed than 7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tests_see_it_beside_what_became_of_the_event()
    {
        await using var north = await Host.Start(this, forget: (_, _, _) => Task.FromResult(No));
        var work = await north.App.Services.Track(() => north.Tell(1), allowFailures: true, Token);
        Assert.IsType<Delivery.Done>(Assert.Single(work.Events).Outcome);
        Assert.Equal(
            [("boards.ForgetRegion", false), ("boards.ShowRegion", true)],
            work.Attempts.Where(attempt => attempt.Handler is not null).Select(attempt => (attempt.Handler!, attempt.Outcome is Delivery.Done)).Order());
        Assert.StartsWith("Event boards.region-changed of boards for boards.ForgetRegion, attempt 1, failed: region.slow", $"{Assert.Single(work.Failures)}", StringComparison.Ordinal);

        // What waits to be tried again is forgotten with everything else.
        await north.App.Services.ClearWork(Token);
        await north.App.Services.RunUntil(_clock.GetUtcNow().AddHours(1), _clock.SetUtcNow, Token);
        Assert.Equal([1], north.Forgotten);
    }

    [Fact]
    public async Task Nothing_is_tracked_while_a_host_listens()
    {
        await using var north = await Host.Start(this, workers: options => options.EveryHost = true);
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => north.App.Services.Track(() => north.Tell(1), cancellationToken: Token));
        Assert.Contains("EveryHost", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_can_be_replaced_in_a_test()
    {
        var replaced = new List<int>();
        await using var north = await Host.Start(this, replace: services => services.ReplaceHandler("boards.ForgetRegion", (envelope, _) =>
        {
            replaced.Add(envelope.Read<RegionChanged>().Number);
            return Task.CompletedTask;
        }));
        await north.Tell(1);
        await north.Work();
        Assert.Equal([1], replaced);
        Assert.Empty(north.Forgotten);
        Assert.Equal([1], north.Shown);
    }

    [Fact]
    public async Task Its_behaviors_are_around_it_and_it_knows_who_caused_the_event()
    {
        var seen = new List<string>();
        await using var north = await Host.Start(
            this,
            forget: (changed, context, _) =>
            {
                seen.Add($"{changed.Number} {context["tenant"]}");
                return Task.FromResult(Result.Ok);
            },
            watch: new WatchPlan
            {
                Around = async (message, work, next, _) =>
                {
                    seen.Add($"before {work.Name} {work.Attempt}");
                    var delivery = await next();
                    seen.Add($"after {delivery is Delivery.Done}");
                    return delivery;
                },
            });
        await north.Tell(1, context => context["tenant"] = "blue");
        await north.Work();
        Assert.Equal(["before boards.ForgetRegion 1", "1 blue", "after True"], seen);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(20, limit.Token);
        }
    }

    /// <summary>One of several hosts, and what happened on it.</summary>
    private sealed class Host : ILoggerProvider, ILogger, IAsyncDisposable
    {
        public BoardApp App { get; private set; } = null!;

        public ConcurrentQueue<int> Forgotten { get; } = new();

        public ConcurrentQueue<int> Shown { get; } = new();

        public ConcurrentQueue<int> Counted { get; } = new();

        public ConcurrentQueue<string> Log { get; } = new();

        public static async Task<Host> Start(
            EveryHostTests test, TimeProvider? clock = null, bool works = false, Host? join = null,
            Func<RegionChanged, IWorkContext, CancellationToken, Task<Result>>? forget = null, Action<WorkerOptions>? workers = null,
            Action<DbContextOptionsBuilder>? options = null, Action<IServiceCollection>? replace = null, WatchPlan? watch = null)
        {
            var host = new Host();
            host.App = await BoardApp.Start(
                test._postgres, clock: clock ?? test._clock, options: options, watch: watch, join: join?.App,
                workers: settings =>
                {
                    settings.Enabled = works;
                    settings.Jitter = 0;
                    settings.PollInterval = TimeSpan.FromMilliseconds(200);
                    workers?.Invoke(settings);
                },
                replace: services =>
                {
                    services.AddLogging(logging => logging.AddProvider(host));
                    replace?.Invoke(services);
                },
                region: new RegionPlan
                {
                    Forget = (changed, context, token) =>
                    {
                        host.Forgotten.Enqueue(changed.Number);
                        return forget?.Invoke(changed, context, token) ?? Task.FromResult(Result.Ok);
                    },
                    Show = changed => host.Shown.Enqueue(changed.Number),
                    Count = changed => host.Counted.Enqueue(changed.Number),
                });
            return host;
        }

        public Task Work() => App.RunDueWork();

        public async Task Tell(int number, Action<IWorkContext>? context = null)
        {
            // The order is that of the clock, to the millisecond.
            (App.Services.GetRequiredService<TimeProvider>() as FakeTimeProvider)?.Advance(TimeSpan.FromMilliseconds(1));
            Assert.True((await App.Commit((store, services) =>
            {
                context?.Invoke(services.GetRequiredService<IWorkContext>());
                return Task.FromResult<object>(store.Add(Board.Start(BoardId.New(), "events").Then(open => open.Tell(new RegionChanged("north", number)))));
            })).Succeeded);
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Log.Enqueue($"{logLevel}: {formatter(state, exception)}");
            }
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    /// <summary>Lets the second of two queries of a look fail.</summary>
    private sealed class Broken : DbCommandInterceptor
    {
        public bool Fails { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Fails && command.CommandText.Contains("payload", StringComparison.Ordinal) && command.CommandText.Contains("ids", StringComparison.Ordinal)
                && !command.CommandText.Contains("lease_token =", StringComparison.Ordinal))
            {
                Fails = false;
                throw new InvalidOperationException("The database is gone.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
