using Ryoiki;

namespace Boards;

// What must not stay in the database once it was used.

[Event("boards.invited")]
public sealed partial record Invited(int Number, [Secret] string Token);

[On]
public static partial class GreetInvited
{
    static Task<Result> Handle(Invited invited, InvitationPlan plan) => plan.Send(invited.Number, invited.Token);

    static InvitationLost GaveUp(Invited invited, Failure failure) => new(invited.Number, invited.Token.Length, $"{failure}");
}

/// <summary>Tells what the one that gave up still knew, without the secret itself.</summary>
[Event("boards.invitation-lost")]
public sealed partial record InvitationLost(int Number, int Length, string Failure);

[Job("deliver", Key = nameof(Args.Number), Unique = true)]
public static partial class DeliverInvitation
{
    public sealed record Args(int Number, [Secret] string Token, [property: Secret] string? Pin = null);

    static Task<Result> Handle(Args args, InvitationPlan plan) => plan.Send(args.Number, $"{args.Token}{args.Pin}");

    static InvitationLost GaveUp(Args args, Failure failure) => new(args.Number, args.Token.Length, $"{failure}");
}

[Job("deliver-all", Batch = 5, Queue = "batches")]
public static partial class DeliverAll
{
    public sealed record Args(int Number, [Secret] string Token);

    static async Task<Result> Handle(IReadOnlyList<Args> batch, InvitationPlan plan) =>
        await plan.Send(batch.Count, string.Join(' ', batch.Select(args => args.Token)));
}

/// <summary>What becomes of an invitation. Each test supplies its own.</summary>
public sealed record InvitationPlan(Func<int, string, Task<Result>> Send);
