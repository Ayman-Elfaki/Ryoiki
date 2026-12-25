using Ryoiki;

namespace Boards;

[Event("boards.pinged")]
public sealed partial record Pinged(int Number);

/// <summary>Raised when a ping was given up, by a handler or a job.</summary>
[Event("boards.ping_lost")]
public sealed partial record PingLost(string By, int Number, string Code, string Message);

/// <summary>What becomes of a ping. Each test supplies its own.</summary>
/// <param name="Answer">Gets who asks and the number.</param>
public sealed record PingPlan(Func<string, int, Task<Result>> Answer)
{
    public PingPlan(Func<string, int, Result> answer) : this((by, number) => Task.FromResult(answer(by, number)))
    {
    }
}

public class OddException(string message) : Exception(message);

public sealed class VeryOddException(string message) : OddException(message);

[On]
[OnError<OddException>(Reaction.Skip)]
[OnError<ArgumentException>(Reaction.GiveUp)]
[OnError<ArgumentNullException>(Reaction.Retry)]
[OnError<TimeoutException>(Reaction.Pause, For = "00:10:00")]
[OnError("ping.refused", Reaction.GiveUp)]
[OnError("ping.old", Reaction.Skip)]
public static partial class Echo
{
    static Task<Result> Handle(Pinged pinged, PingPlan plan, IJobScheduler jobs, TimeProvider clock)
    {
        Remind.Enqueue(jobs, new("echo"), clock.GetUtcNow().AddYears(1));
        return plan.Answer("echo", pinged.Number);
    }

    static PingLost GaveUp(Pinged pinged, Failure failure) => new("echo", pinged.Number, failure.Code, failure.Message);
}

/// <summary>Has no rules of its own.</summary>
[On]
public static partial class SecondEcho
{
    static Task<Result> Handle(Pinged pinged, PingPlan plan) => plan.Answer("second", pinged.Number);
}

[Job("ping")]
[OnError<OddException>(Reaction.Skip)]
[OnError<ArgumentException>(Reaction.GiveUp)]
[OnError<ArgumentNullException>(Reaction.Retry)]
[OnError<TimeoutException>(Reaction.Pause, For = "00:10:00")]
[OnError("ping.refused", Reaction.GiveUp)]
[OnError("ping.old", Reaction.Skip)]
public static partial class Ping
{
    public sealed record Args(int Number);

    static Task<Result> Handle(Args args, PingPlan plan) => plan.Answer("job", args.Number);

    /// <summary>Says nothing about negative ones and breaks at zero.</summary>
    static PingLost? GaveUp(Args args, Failure failure) => args.Number < 0 ? null : new("job", args.Number / (args.Number == 0 ? 0 : 1), failure.Code, failure.Message);
}

/// <summary>Has rules, and takes spaces away.</summary>
[Value<string>(MinLength = 1, MaxLength = 10)]
public sealed partial record Greeting
{
    private static string Normalize(string value) => value.Trim();
}

/// <summary>Has arguments that a person can get wrong.</summary>
[Job("greet")]
public static partial class Greet
{
    public sealed record Args(Greeting Text, int Times, string? Note = null);

    static Task<Result> Handle(Args args, PingPlan plan) => plan.Answer($"greet {args.Text} {args.Note}", args.Times);
}

[Id]
public readonly partial record struct AlarmId;

[Event("boards.alarm_set")]
public sealed partial record AlarmSet(AlarmId AlarmId, bool IsBroken);

/// <summary>A workflow whose steps fail.</summary>
[Workflow]
[OnError<OddException>(Reaction.Skip)]
public closed partial record Alarm(AlarmId Id)
{
    [On]
    public static Decision<Armed> Begin(AlarmSet set) => set.IsBroken ? throw new OddException("Broken.") : new Armed(set.AlarmId);

    public sealed partial record Armed(AlarmId Id) : Alarm(Id)
    {
        [On(After = "00:10:00")]
        public Decision<Armed> Ring() => throw new VeryOddException($"No bell for {Id}.");
    }
}

/// <summary>Something else can happen between loading and saving.</summary>
[Feature(RetryOnConflict = 2)]
public static partial class AddCardAgain
{
    public sealed record Command(BoardId Id, string Text, long? Version = null);

    static async Task<Decision<Board.Open>> Handle(
        Command command, [Load(Version = "Version")] Board.Open board, PingPlan plan) =>
        await plan.Answer("feature", board.Columns[0].Cards.Count) is { Succeeded: false } refused ? refused.Error() : board.Add(command.Text);

    private static Error Error(this Result result) => result.TryGetValue(out Error? error) ? error : throw new InvalidOperationException();
}

/// <summary>Loads by hand what it decides about, and only reads the other board.</summary>
[Feature(RetryOnConflict = 3)]
public static partial class CopyFirstCard
{
    public sealed record Command(BoardId Id, BoardId From);

    static async Task<Decision<Board.Open>> Handle(
        Command command, [Load(Key = "Id")] Board.Open board, IAggregateStore<Board, BoardId> store, PingPlan plan, CancellationToken cancellationToken)
    {
        var from = (Board.Open)(await store.Find(command.From, cancellationToken))!;
        await plan.Answer("feature", 0);
        return board.Add(from.Columns[0].Cards[0].Text);
    }
}

[Feature(RetryOnConflict = 3)]
public static partial class RentAgain
{
    public sealed record Command(LockerId Id, OfficeId Office, string Label);

    static async Task<Decision<Locker.Rented>> Handle(Command command, PingPlan plan)
    {
        await plan.Answer("feature", 0);
        return Locker.Rent(command.Id, command.Office, command.Label);
    }
}
