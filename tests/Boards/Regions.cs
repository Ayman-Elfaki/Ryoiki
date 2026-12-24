using Ryoiki;

namespace Boards;

// What every host has to know, because each of them keeps something in memory.

[Event("boards.region-changed")]
public sealed partial record RegionChanged(string Region, int Number);

/// <summary>Empties what a host keeps in memory. Only one of its reasons to fail is worth another try.</summary>
[On(EveryHost = true), Watched]
[OnError("region.unknown", Reaction.Skip)]
[OnError("region.closed", Reaction.GiveUp)]
[OnError("region.busy", Reaction.Pause, For = "00:10:00")]
public static partial class ForgetRegion
{
    static Task<Result> Handle(RegionChanged changed, RegionPlan plan, IWorkContext context, CancellationToken cancellationToken) =>
        plan.Forget(changed, context, cancellationToken);
}

/// <summary>The other one that runs everywhere.</summary>
[On(EveryHost = true)]
public static partial class ShowRegion
{
    static void Handle(RegionChanged changed, RegionPlan plan) => plan.Show(changed);
}

/// <summary>What must happen only once.</summary>
[On]
public static partial class CountRegion
{
    static void Handle(RegionChanged changed, RegionPlan plan) => plan.Count(changed);
}

/// <summary>What the handlers do. Each host of a test has its own.</summary>
public sealed class RegionPlan
{
    public Func<RegionChanged, IWorkContext, CancellationToken, Task<Result>> Forget { get; init; } = (_, _, _) => Task.FromResult(Result.Ok);

    public Action<RegionChanged> Show { get; init; } = _ => { };

    public Action<RegionChanged> Count { get; init; } = _ => { };
}
