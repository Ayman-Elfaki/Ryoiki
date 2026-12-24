using Ryoiki;

namespace Boards;

/// <summary>Can be called off and moved.</summary>
[Job("call", Key = nameof(Args.Board))]
public static partial class Call
{
    public sealed record Args(BoardId Board, int Number);

    static Task<Result> Handle(Args args, PingPlan plan) => plan.Answer("call", args.Number);
}

/// <summary>Only the last one for a topic counts.</summary>
[Job("digest", Key = nameof(Args.Topic), Unique = true)]
public static partial class Digest
{
    public sealed record Args(string Topic, int Number);

    static Task<Result> Handle(Args args, PingPlan plan) => plan.Answer("digest", args.Number);
}

/// <summary>Runs at most once an hour for the same board, and adds a card to it.</summary>
[Job("stamp", Key = nameof(Args.Id), UniqueFor = "01:00:00")]
public static partial class StampBoard
{
    public sealed record Args(BoardId Id, int Number);

    static async Task<Decision<Board.Open>> Handle(Args args, [Load] Board.Open board, PingPlan plan) =>
        (await plan.Answer("stamp", args.Number)).TryGetValue(out Error? error) ? error : board.Add($"stamp {args.Number}");
}

/// <summary>Is of no use after ten minutes.</summary>
[Job("offer", ExpiresAfter = "00:10:00")]
public static partial class Offer
{
    public sealed record Args(int Number);

    static Task<Result> Handle(Args args, PingPlan plan) => plan.Answer("offer", args.Number);

    static PingLost GaveUp(Args args, Failure failure) => new("offer", args.Number, failure.Code, failure.Message);
}

/// <summary>Cancels what waits, and then maybe queues another.</summary>
[Feature]
public static partial class CallAgain
{
    public sealed record Command(BoardId Id, string Text, DateTimeOffset? At);

    static Decision<Board.Open> Handle(Command command, [Load] Board.Open board, IJobScheduler jobs)
    {
        Call.Cancel(jobs, command.Id);
        if (command.At is { } at)
        {
            Call.Enqueue(jobs, new(command.Id, 1), at);
        }

        return command.Text is "" ? new DomainError("text.empty", "There is no text.") : board.Add(command.Text);
    }
}

/// <summary>The same for a list of decisions, each of which commits on its own.</summary>
[Feature]
public static partial class CallAllAgain
{
    public sealed record Command(string Title, DateTimeOffset At);

    static IEnumerable<Decision<Board.Open>> Handle(
        Command command, [Load<Titled>(Max = 10)] IReadOnlyList<Board.Open> boards, IJobScheduler jobs)
    {
        foreach (var board in boards)
        {
            Call.Enqueue(jobs, new(board.Id, 1), command.At);
            Call.Cancel(jobs, board.Id);
            Call.Enqueue(jobs, new(board.Id, 2), command.At);
        }

        return boards.Select(board => board.Add("called"));
    }
}
