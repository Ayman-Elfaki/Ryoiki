using System.Runtime.CompilerServices;
using Ryoiki;

namespace Boards;

/// <summary>Lets a test see and change what goes on around an event handler, a job or a workflow.</summary>
[Behavior(typeof(Watch<>)), Behavior(typeof(WatchFeature<,>))]
[AttributeUsage(AttributeTargets.Class)]
public sealed class WatchedAttribute : Attribute;

/// <summary>Notes that it is around the other one, or in it.</summary>
[Behavior(typeof(Note<,>))]
[AttributeUsage(AttributeTargets.Class)]
public sealed class NotedAttribute : Attribute;

/// <summary>What becomes of whatever is watched. Each test supplies its own.</summary>
public sealed class WatchPlan
{
    public Func<object?, WorkInfo, Next<Delivery>, IServiceProvider, Task<Delivery>> Around { get; init; } = (_, _, next, _) => next();

    public Action<string> Note { get; init; } = _ => { };

    /// <summary>What the handlers and jobs in this file do.</summary>
    public Func<string, IServiceProvider, Task<Result>> Run { get; init; } = (_, _) => Task.FromResult(Result.Ok);
}

public sealed class Watch<TMessage>(WatchPlan plan, IWorkContext context, IServiceProvider services) : IBehavior<TMessage, Delivery>
{
    public Task<Delivery> Handle(TMessage message, Next<Delivery> next, CancellationToken cancellationToken) =>
        plan.Around(message, context.Work!, next, services);
}

public sealed class WatchFeature<TMessage, TResponse>(WatchPlan plan) : IBehavior<TMessage, Result<TResponse>> where TResponse : notnull
{
    public Task<Result<TResponse>> Handle(TMessage message, Next<Result<TResponse>> next, CancellationToken cancellationToken)
    {
        plan.Note($"feature {message}");
        return next();
    }
}

public sealed class Note<TMessage, TOutcome>(WatchPlan plan) : IBehavior<TMessage, TOutcome> where TOutcome : IOutcome
{
    public async Task<TOutcome> Handle(TMessage message, Next<TOutcome> next, CancellationToken cancellationToken)
    {
        plan.Note("in");
        var outcome = await next();
        plan.Note(outcome.Succeeded ? "out" : "failed");
        return outcome;
    }
}

public enum Volume
{
    Low,
    High,
}

[Event("boards.noticed")]
public sealed partial record Noticed([Traced] BoardId BoardId, [Traced] int Number, [property: Traced] Volume? Volume = null);

[On, Watched, Noted]
public static partial class Observe
{
    static Task<Result> Handle(Noticed noticed, WatchPlan plan, IServiceProvider services) => plan.Run("observe", services);

    static WatchLost GaveUp(Failure failure) => new("observe");
}

/// <summary>Has the same behavior around it as the handler.</summary>
[Feature, Noted]
public static partial class LookAround
{
    static Task<Result> Handle(WatchPlan plan, IServiceProvider services) => plan.Run("look", services);
}

/// <summary>Handles the same event without anything around it.</summary>
[On]
public static partial class Overlook
{
    static Task<Result> Handle(Noticed noticed, WatchPlan plan, IServiceProvider services) => plan.Run("overlook", services);
}

[Event("boards.watch_lost")]
public sealed partial record WatchLost(string By);

[On]
public static partial class HearOfLoss
{
    static Task<Result> Handle(WatchLost lost, WatchPlan plan, IServiceProvider services) => plan.Run($"{lost.By} lost", services);
}

/// <summary>Changes a board, so that its commit can fail.</summary>
[Job("watch"), Watched]
public static partial class WatchBoard
{
    public sealed record Args([property: Traced] BoardId Board, string Text);

    static async Task<Decision<Board.Open>> Handle(Args args, [Load] Board.Open board, IJobScheduler jobs, WatchPlan plan, IServiceProvider services, TimeProvider clock)
    {
        Remind.Enqueue(jobs, new("watch"), clock.GetUtcNow().AddYears(1));
        return (await plan.Run("watch", services)).TryGetValue(out Error? error) ? error : board.Add(args.Text);
    }

    static WatchLost GaveUp(Failure failure) => new("watch");
}

[Job("watch-once", Key = nameof(Args.Number), UniqueFor = "01:00:00"), Watched]
public static partial class WatchOnce
{
    public sealed record Args(int Number);

    static Task<Result> Handle(Args args, WatchPlan plan, IServiceProvider services) => plan.Run("once", services);
}

[Job("watch-many", Batch = 5), Watched]
public static partial class WatchMany
{
    public sealed record Args([Traced] int Number);

    static Task<Result> Handle(IReadOnlyList<Args> batch, WatchPlan plan, IServiceProvider services) =>
        plan.Run(string.Join(' ', batch.Select(args => args.Number)), services);
}

/// <summary>Has nothing that a behavior could see.</summary>
[Job("watch-nothing"), Watched]
public static partial class WatchNothing
{
    static Task<Result> Handle(WatchPlan plan, IServiceProvider services) => plan.Run("nothing", services);
}

[Id]
public readonly partial record struct VigilId;

[Event("boards.vigil_begun")]
public sealed partial record VigilBegun([Traced] VigilId VigilId);

[Event("boards.vigil_over")]
public sealed partial record VigilOver(VigilId VigilId);

[Workflow, Watched]
public closed partial record Vigil(VigilId Id)
{
    [On]
    public static Decision<Awake> Begin(VigilBegun begun) => new Awake(begun.VigilId);

    public sealed partial record Awake(VigilId Id) : Vigil(Id)
    {
        [On(After = "00:10:00")]
        public Decision<Asleep> Sleep() => new Asleep(Id).Raise(new VigilOver(Id));
    }

    public sealed partial record Asleep(VigilId Id) : Vigil(Id);
}

[On]
public static partial class HearOfVigil
{
    static Task<Result> Handle(VigilOver over, WatchPlan plan, IServiceProvider services) => plan.Run("vigil over", services);
}

/// <summary>Who may put names on the list, and what is on it.</summary>
public sealed class GuestList(ICurrentUser user) : IPolicy
{
    public bool WasAsked { get; private set; }

    public ValueTask<bool> Allows(ICurrentUser caller, CancellationToken cancellationToken) => new(user.IsAuthenticated);

    public async Task<bool> Has(string name, CancellationToken cancellationToken)
    {
        WasAsked = true;
        await Task.Delay(1, cancellationToken);
        return name.StartsWith("known", StringComparison.Ordinal);
    }
}

/// <summary>Asks a service about each name, one after another.</summary>
[Feature(Verb.Post, "/invitations"), Require<GuestList>, Watched]
public static partial class Invite
{
    public sealed record Command([Traced] string First, string Second);

    static async IAsyncEnumerable<Violation> Validate(Command command, GuestList list, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var name in new[] { command.First, command.Second })
        {
            if (await list.Has(name, cancellationToken))
            {
                yield return new Violation(name, "Is already invited.");
            }
        }
    }

    static string Handle(Command command) => $"{command.First} and {command.Second}";
}

/// <summary>The same with a list at the end. Services come in any order.</summary>
[Feature, Require<GuestList>]
public static partial class InviteOne
{
    public sealed record Command(string Name);

    static async Task<IReadOnlyList<Violation>> Validate(CancellationToken cancellationToken, GuestList list, Command command) =>
        await list.Has(command.Name, cancellationToken) ? [new Violation("name", "Is already invited.")] : [];

    static string Handle(Command command) => command.Name;
}
