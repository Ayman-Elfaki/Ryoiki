using Ryoiki;

namespace Boards;

/// <summary>Those about the same thing run one after another.</summary>
[Job("move", Key = nameof(Args.Thing), Queue = "keyed", ExpiresAfter = "01:00:00")]
public static partial class Move
{
    public sealed record Args(int Thing, int Number);

    static Task<Result> Handle(Args args, MovePlan plan, CancellationToken cancellationToken) => plan.Move(args.Thing, args.Number, cancellationToken);
}

/// <summary>What a move does. Each test supplies its own.</summary>
public sealed record MovePlan(Func<int, int, CancellationToken, Task<Result>> Move);

[Event("boards.opened", Key = nameof(Thing))]
public sealed partial record Opened(int Thing, int Number);

/// <summary>Another event about the same thing.</summary>
[Event("boards.closed", Key = nameof(Thing))]
public sealed partial record Closed(int Thing, int Number);

[On]
public static partial class FollowOpened
{
    static Task<Result> Handle(Opened opened, MovePlan plan, CancellationToken cancellationToken) => plan.Move(opened.Thing, opened.Number, cancellationToken);
}

[On]
public static partial class FollowClosed
{
    static Task<Result> Handle(Closed closed, MovePlan plan, CancellationToken cancellationToken) => plan.Move(closed.Thing, closed.Number, cancellationToken);
}

/// <summary>Adds a card for each number, all of them at once.</summary>
[Job("collect", Batch = 5, Queue = "batches", ExpiresAfter = "01:00:00")]
public static partial class Collect
{
    public sealed record Args(string Title, int Number);

    static Titled Which(IReadOnlyList<Args> batch) => new(batch[0].Title);

    static async Task<Decision<Board.Open>> Handle(
        IReadOnlyList<Args> batch, [Load<Titled>(Max = 1)] IReadOnlyList<Board.Open> boards, CollectPlan plan, CancellationToken cancellationToken)
    {
        var text = string.Join(' ', batch.Select(args => args.Number));
        return (await plan.Collect([.. batch.Select(args => args.Number)], cancellationToken)).TryGetValue(out Error? error) ? error : boards[0].Add(text);
    }

    static PingLost GaveUp(Args args, Failure failure) => new("collect", args.Number, failure.Code, failure.Message);
}

/// <summary>What becomes of a batch. Each test supplies its own.</summary>
public sealed record CollectPlan(Func<int[], CancellationToken, Task<Result>> Collect);

/// <summary>A batch never holds two that are about the same thing.</summary>
[Job("sort", Batch = 5, Key = nameof(Args.Thing), Queue = "batches")]
public static partial class Sort
{
    public sealed record Args(int Thing, int Number);

    static Task<Result> Handle(IReadOnlyList<Args> batch, CollectPlan plan, CancellationToken cancellationToken) =>
        plan.Collect([.. batch.Select(args => args.Number)], cancellationToken);
}

/// <summary>May take longer than other jobs.</summary>
[Job("study", Timeout = "00:05:00")]
public static partial class Study
{
    public sealed record Args(int Number);

    static Task<Result> Handle(Args args, MovePlan plan, CancellationToken cancellationToken) => plan.Move(0, args.Number, cancellationToken);
}
