using Ryoiki;

namespace Boards;

/// <summary>What a hold does. Tests decide how long it takes.</summary>
public sealed class HoldPlan(Func<int, CancellationToken, Task> hold)
{
    public Task Hold(int number, CancellationToken cancellationToken) => hold(number, cancellationToken);
}

/// <summary>Takes long, so it is in a queue of its own.</summary>
[Job("hold", Queue = "slow")]
public static partial class Hold
{
    public sealed record Args(int Number);

    static Task Handle(Args args, HoldPlan plan, CancellationToken cancellationToken) => plan.Hold(args.Number, cancellationToken);
}
