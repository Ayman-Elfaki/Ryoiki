using Boards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

/// <summary>When recurring jobs run, and how to interfere with that.</summary>
public sealed class ScheduleTests(Postgres postgres)
{
    private static readonly DateTimeOffset _start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(_start);
    private readonly List<DateTimeOffset> _ran = [];

    private Func<Task<Delivery>> _run = () => Task.FromResult<Delivery>(new Delivery.Done());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The tests run without any culture, and then Windows only knows its own names.</summary>
    private static string Berlin => OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Berlin";

    /// <summary>In 2027 the clocks of Berlin go forward on 28 March and back on 31 October, both at 01:00 UTC.</summary>
    [Theory]
    [InlineData("0 6 * * *", "2027-01-10T12:00Z", "2027-01-11T05:00Z")]
    [InlineData("0 6 * * *", "2027-07-10T12:00Z", "2027-07-11T04:00Z")]
    [InlineData("30 2 * * *", "2027-03-28T00:00Z", "2027-03-28T01:00Z")]
    [InlineData("30 2 * * *", "2027-03-28T01:00Z", "2027-03-29T00:30Z")]
    [InlineData("30 2 * * *", "2027-10-30T23:00Z", "2027-10-31T00:30Z")]
    [InlineData("30 2 * * *", "2027-10-31T00:30Z", "2027-11-01T01:30Z")]
    [InlineData("*/30 * * * *", "2027-03-28T00:30Z", "2027-03-28T01:00Z")]
    [InlineData("*/30 * * * *", "2027-10-31T00:30Z", "2027-10-31T01:00Z")]
    [InlineData("*/30 * * * *", "2027-10-31T01:00Z", "2027-10-31T01:30Z")]
    public async Task A_job_runs_by_the_clocks_of_its_time_zone(string cron, string now, string next)
    {
        _clock.AdjustTime(DateTimeOffset.Parse(now, null));
        await using var app = await Start(new JobDefinition("boards", "tick", cron, null, Run) { TimeZone = Berlin });
        await app.RunDueWork();
        Assert.Equal(DateTimeOffset.Parse(next, null), Assert.Single(await List(app)).Next);
        Assert.Equal(DateTimeOffset.Parse(next, null).UtcDateTime, await app.Scalar<DateTime>("SELECT due_at FROM boards.jobs"));

        _clock.AdjustTime(DateTimeOffset.Parse(next, null));
        await app.RunDueWork();
        Assert.Single(_ran);
    }

    [Fact]
    public async Task A_host_that_does_not_know_a_time_zone_does_not_start()
    {
        await using var app = await Start(new JobDefinition("boards", "tick", "0 6 * * *", null, Run) { TimeZone = "Europe/Bearlin" }, works: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(app.Start);
        await app.Stop();
        Assert.Contains("tick of boards needs the time zone 'Europe/Bearlin'", error.Message);
    }

    /// <summary>It has nothing to do with jobs, so it need not know their time zones.</summary>
    [Fact]
    public async Task A_host_without_workers_starts_with_any_time_zone()
    {
        await using var app = await Start(new JobDefinition("boards", "tick", "0 6 * * *", null, Run) { TimeZone = "Europe/Bearlin" });
        await app.Start();
        await app.Stop();
        Assert.Null(Assert.Single(await List(app)).Next);
    }

    [Fact]
    public async Task The_recurring_jobs_are_listed()
    {
        await using var app = await Start(Hourly());
        Assert.Equal(new Schedule("tick", null, null, TimeSpan.FromHours(1), _start.AddHours(1), null, null), Assert.Single(await List(app)));

        await Pass(app, 1);
        await Schedules(app).Pause("tick", Token);
        Assert.Equal(
            new Schedule("tick", null, null, TimeSpan.FromHours(1), null, _start.AddHours(1), _start.AddHours(1)), Assert.Single(await List(app)));
    }

    [Fact]
    public async Task A_paused_job_does_not_run_and_does_not_catch_up_afterwards()
    {
        await using var app = await Start(Hourly());
        await Pass(app, 1);
        Assert.True((await Schedules(app).Pause("tick", Token)).Succeeded);
        Assert.True((await Schedules(app).Pause("tick", Token)).Succeeded);
        await Pass(app, 3);
        Assert.Equal([1], Hours());
        Assert.Equal("done paused paused paused waiting", await States(app));

        Assert.True((await Schedules(app).Resume("tick", Token)).Succeeded);
        Assert.True((await Schedules(app).Resume("tick", Token)).Succeeded);
        await app.RunDueWork();
        Assert.Equal([1], Hours());
        await Pass(app, 1);
        Assert.Equal([1, 5], Hours());
    }

    /// <summary>The next run was queued before the pause and is due after it, on every host.</summary>
    [Fact]
    public async Task A_pause_between_two_runs_changes_nothing()
    {
        await using var app = await Start(Hourly());
        await app.RunDueWork();
        await Schedules(app).Pause("tick", Token);
        await app.RunDueWork();
        await Schedules(app).Resume("tick", Token);
        await Pass(app, 1);
        Assert.Equal([1], Hours());
    }

    [Fact]
    public async Task What_was_due_while_nobody_worked_is_not_made_up_for_after_a_pause()
    {
        await using var app = await Start(Hourly());
        await app.RunDueWork();
        await Schedules(app).Pause("tick", Token);
        _clock.Advance(TimeSpan.FromHours(3));
        await Schedules(app).Resume("tick", Token);
        await app.RunDueWork();
        Assert.Empty(_ran);

        // Without a pause it is only late.
        _clock.Advance(TimeSpan.FromHours(3));
        await app.RunDueWork();
        Assert.Equal([6], Hours());
        await Schedules(app).Resume("tick", Token);
    }

    [Fact]
    public async Task All_hosts_follow_a_pause_also_those_that_start_later()
    {
        var job = Hourly();
        await using var app = await Start(job);
        await Host(app, job).RunOnce(Token);
        await Schedules(app).Pause("tick", Token);
        _clock.Advance(TimeSpan.FromHours(1));
        await Host(app, job).RunOnce(Token);
        Assert.Empty(_ran);
        Assert.StartsWith("paused", await States(app));
    }

    [Fact]
    public async Task A_run_in_between_leaves_the_others_alone()
    {
        await using var app = await Start(Hourly());
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True((await Schedules(app).Trigger("tick", Token)).Succeeded);

        // It is about to run already.
        Assert.IsType<Error.Conflict>(Error(await Schedules(app).Trigger("tick", Token)));
        await app.RunDueWork();
        Assert.Equal([_start.AddMinutes(30)], _ran);

        _clock.Advance(TimeSpan.FromMinutes(30));
        await app.RunDueWork();
        await Pass(app, 1);
        Assert.Equal([_start.AddMinutes(30), _start.AddHours(1), _start.AddHours(2)], _ran);
    }

    /// <summary>Otherwise everything that the schedule does from then on would look like their doing.</summary>
    [Fact]
    public async Task Only_the_run_by_hand_was_caused_by_whoever_asked_for_it()
    {
        List<(Guid? User, string Id)> causes = [];
        var customer = Guid.NewGuid();
        var user = new Caller { Current = customer };
        var job = new JobDefinition("boards", "tick", null, TimeSpan.FromHours(1), (services, _, _) =>
        {
            var context = services.GetRequiredService<IWorkContext>();
            causes.Add((context.CausedBy<BoardId>()?.Value, context.CorrelationId));
            return Task.FromResult<Delivery>(new Delivery.Done());
        });
        await using var app = await BoardApp.Start(postgres, clock: _clock, replace: services =>
            services.AddSingleton(job).Replace(ServiceDescriptor.Singleton<ICurrentUser>(user)));
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True((await Schedules(app).Trigger("tick", Token)).Succeeded);
        user.Current = null;
        await Pass(app, 2);

        Assert.Equal([customer, null, null], causes.Select(cause => cause.User));
        Assert.Equal(3, causes.Select(cause => cause.Id).Distinct().Count());
    }

    private sealed class Caller : ICurrentUser
    {
        public Guid? Current { get; set; }

        public bool IsAuthenticated => Current is not null;

        public TId Id<TId>() where TId : struct, IId<TId> => Current is { } id ? TId.From(id) : throw new AccessDeniedException();

        public bool HasClaim(string type, string value) => false;

        public IReadOnlyList<string> Claims(string type) => [];
    }

    [Fact]
    public async Task A_paused_job_can_still_be_run_by_hand()
    {
        await using var app = await Start(Hourly());
        await Schedules(app).Pause("tick", Token);
        await Schedules(app).Trigger("tick", Token);
        await app.RunDueWork();
        Assert.Equal([0], Hours());
        await Pass(app, 1);
        Assert.Equal([0], Hours());
    }

    /// <summary>The next one is queued ahead, so it is there already, and another host could start it.</summary>
    [Fact]
    public async Task A_run_by_hand_that_takes_long_does_not_overlap_with_the_next_one()
    {
        await using var app = await Start(Hourly());
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromMinutes(59.5));
        await Schedules(app).Trigger("tick", Token);
        _run = async () =>
        {
            _run = () => throw new InvalidOperationException("Runs beside the other.");
            _clock.Advance(TimeSpan.FromMinutes(0.5));
            Assert.Equal(1, await Host(app, Hourly()).RunOnce(Token));
            _run = () => Task.FromResult<Delivery>(new Delivery.Done());
            return new Delivery.Done();
        };
        await app.RunDueWork();
        Assert.Equal([_start.AddMinutes(59.5)], _ran);
        Assert.Contains("overlapping", await States(app));

        await Pass(app, 1);
        Assert.Equal([_start.AddMinutes(59.5), _start.AddHours(2)], _ran);
    }

    /// <summary>Whoever asked for it looked a moment before the other one started, so it is saved while that runs.</summary>
    [Fact]
    public async Task A_run_by_hand_waits_for_one_that_has_just_started()
    {
        await using var app = await Start(Hourly());
        await app.RunDueWork();
        _run = async () =>
        {
            _run = () => throw new InvalidOperationException("Runs beside the other.");
            await app.Enqueue(jobs => jobs.Enqueue("tick", null, _clock.GetUtcNow(), "triggered"));
            Assert.Equal(1, await Host(app, Hourly()).RunOnce(Token));
            _run = () => Task.FromResult<Delivery>(new Delivery.Done());
            return new Delivery.Done();
        };
        _clock.Advance(TimeSpan.FromHours(1));
        await app.RunDueWork();
        Assert.Equal([_start.AddHours(1)], _ran);

        _clock.Advance(TimeSpan.FromMinutes(10));
        await app.RunDueWork();
        Assert.Equal([_start.AddHours(1), _start.AddMinutes(70)], _ran);
    }

    [Fact]
    public async Task However_many_ask_at_once_the_runs_do_not_overlap()
    {
        var (running, most, count) = (0, 0, 0);
        var job = new JobDefinition("boards", "tick", null, TimeSpan.FromHours(1), async (_, _, token) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(now);
            Interlocked.Increment(ref count);
            await Task.Delay(5, token);
            Interlocked.Decrement(ref running);
            return new Delivery.Done();
        });
        await using var app = await Start(job);
        await app.RunDueWork();
        JobRunner<BoardsDb>[] hosts = [.. Enumerable.Range(0, 3).Select(_ => Host(app, job))];
        for (var round = 0; round < 20; round++)
        {
            // Now and then the regular one is due at the same moment.
            _clock.Advance(TimeSpan.FromMinutes(20));
            await Task.WhenAll([
                .. Enumerable.Range(0, 4).Select(_ => Schedules(app).Trigger("tick", Token)),
                .. hosts.Select(async host =>
                {
                    for (var i = 0; i < 4; i++)
                    {
                        await host.RunOnce(Token);
                    }
                }),
            ]);
        }

        Assert.Equal(1, most);
        Assert.InRange(count, 10, 80);

        void InterlockedMax(int now)
        {
            for (var seen = Volatile.Read(ref most); now > seen; seen = Volatile.Read(ref most))
            {
                Interlocked.CompareExchange(ref most, now, seen);
            }
        }
    }

    /// <summary>It never started, so it says nothing about whether the job works again.</summary>
    [Fact]
    public async Task A_skipped_run_does_not_hide_that_the_last_one_failed()
    {
        await using var app = await Start(Hourly());
        _run = () => Task.FromResult<Delivery>(new Delivery.Dead("Broken."));
        await Pass(app, 1);
        await Schedules(app).Pause("tick", Token);
        await Pass(app, 1);
        Assert.Equal("dead paused waiting", await States(app));

        await Schedules(app).Resume("tick", Token);
        _run = () => Task.FromResult<Delivery>(new Delivery.Done());
        await Pass(app, 1);
        Assert.Equal("paused done waiting", await States(app));
    }

    [Fact]
    public async Task A_run_that_is_too_late_waits_for_the_next_one()
    {
        await using var app = await Start(Hourly() with { ExpiresAfter = TimeSpan.FromMinutes(10) });
        await app.RunDueWork();
        _clock.Advance(TimeSpan.FromMinutes(71));
        await app.RunDueWork();
        Assert.Empty(_ran);
        _clock.Advance(TimeSpan.FromMinutes(54));
        await app.RunDueWork();
        Assert.Equal([_start.AddMinutes(125)], _ran);
    }

    [Fact]
    public async Task Only_a_recurring_job_has_a_schedule()
    {
        await using var app = await Start(Hourly());
        foreach (var name in new[] { "ping", "unknown", "" })
        {
            Assert.IsType<Error.NotFound>(Error(await Schedules(app).Pause(name, Token)));
            Assert.IsType<Error.NotFound>(Error(await Schedules(app).Resume(name, Token)));
            Assert.IsType<Error.NotFound>(Error(await Schedules(app).Trigger(name, Token)));
        }
    }

    private Task<Delivery> Run(IServiceProvider services, string? args, CancellationToken cancellationToken)
    {
        _ran.Add(_clock.GetUtcNow());
        return _run();
    }

    private JobDefinition Hourly() => new("boards", "tick", null, TimeSpan.FromHours(1), Run);

    private Task<BoardApp> Start(JobDefinition job, bool works = false) =>
        BoardApp.Start(postgres, clock: _clock, workers: options => options.Enabled = works, replace: services => services.AddSingleton(job));

    /// <summary>The worker of another host.</summary>
    private JobRunner<BoardsDb> Host(BoardApp app, JobDefinition job) => new(
        app.Services.GetRequiredService<IServiceScopeFactory>(), _clock, new WorkerOptions(), [job], NullLogger<JobRunner<BoardsDb>>.Instance);

    private async Task Pass(BoardApp app, int hours)
    {
        await app.RunDueWork();
        for (var hour = 0; hour < hours; hour++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            await app.RunDueWork();
        }
    }

    private IEnumerable<int> Hours() => _ran.Select(at => (int)(at - _start).TotalHours);

    private static ISchedules Schedules(BoardApp app) => app.Services.GetRequiredService<ISchedules>();

    private static Task<IReadOnlyList<Schedule>> List(BoardApp app) => Schedules(app).List(Token);

    private static Error Error(Result result) => result.TryGetValue(out Error? error) ? error : throw new InvalidOperationException("It succeeded.");

    private static Task<string> States(BoardApp app) => app.Scalar<string>("""
        SELECT string_agg(CASE WHEN dead_at IS NOT NULL THEN 'dead' WHEN done_at IS NULL THEN 'waiting' ELSE coalesce(failure_kind, 'done') END,
            ' ' ORDER BY due_at) FROM boards.jobs
        """);
}
