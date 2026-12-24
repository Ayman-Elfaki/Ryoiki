using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Boards;

// A module for tests only. It does what the sample has no reason to do.

[Module("boards"), Audience("everyone")]
public static partial class BoardsModule
{
    static partial void OnConfigureServices(IServiceCollection services) => services.AddScoped<OfficeScope>().AddScoped<Pause>().AddScoped<SlidePlan>().AddSingleton<Wire>();
}

public sealed partial class BoardsDb(DbContextOptions<BoardsDb> options, OfficeScope scope) : ModuleDbContext(options)
{
    private OfficeId? Office => scope.Office;

    protected override void OnRowsConfigured(ModelBuilder builder)
    {
        builder.Entity<ClockRow>().Property(row => row.Wall).HasColumnType("timestamp");
        builder.Entity<LockerRow>().HasQueryFilter(row => Office == null || row.Office == Office);
        builder.Entity<ParcelRow>().HasQueryFilter(row => Office == null || row.Office == Office);
        builder.HasSequence<long>("locker_numbers");
        builder.HasConflict("one_label", "locker.label_taken", "Another locker has this label.")
            .HasConflict("no_ghosts", "locker.unknown_office", "There is no such office.");
    }
}

[Id]
public readonly partial record struct BoardId;

[Id]
public readonly partial record struct ColumnId;

[Id]
public readonly partial record struct CardId;

[Entity]
public sealed partial record Card(CardId Id, string Text)
{
    public static Card Create(string text) => new(CardId.New(), text);

    public Card Say(string text) => this with { Text = text };
}

[Entity]
public sealed partial record Column(ColumnId Id, EntityList<Card> Cards)
{
    public static Column Create(params ReadOnlySpan<Card> cards) => new(ColumnId.New(), [.. cards]);

    public Column With(Card card) => this with { Cards = Cards.With(card) };

    public Column Holding(params ReadOnlySpan<Card> cards) => this with { Cards = [.. cards] };
}

[Aggregate]
public closed partial record Board(BoardId Id)
{
    public static Decision<Open> Start(BoardId id, string title, params ReadOnlySpan<Column> columns) => new Open(id, title, [.. columns]);

    public sealed partial record Open(BoardId Id, string Title, EntityList<Column> Columns) : Board(Id)
    {
        public Decision<Open> Arrange(params ReadOnlySpan<Column> columns) => this with { Columns = [.. columns] };

        /// <summary>Takes over the columns of a board that is about to be removed.</summary>
        public Decision<Open> Take(Open other) => this with { Columns = [.. Columns, .. other.Columns] };

        public Decision<Removed<Open>> Remove() => this.AsRemoved();

        public Decision<Open> Ping(int number) => this.Raise(new Pinged(number));

        public Decision<Open> Tell(IEvent what) => this.Raise(what);

        public Decision<Open> Set(AlarmSet alarm) => this.Raise(alarm);

        /// <summary>Adds a card to the first column.</summary>
        public Decision<Open> Add(string text) => this with { Columns = Columns.With(Columns[0].With(Card.Create(text))) };
    }
}

[Specification]
public sealed partial record Titled(string Title)
{
    Expression<Func<Board.Open, bool>> Criteria() => board => board.Title == Title;
}

[Feature]
public static partial class AddCard
{
    public sealed record Command(BoardId Id, string Text);

    static Decision<Board.Open> Handle(Command command, [Load] Board.Open board) => board.Add(command.Text);
}

/// <summary>Calls another feature in the middle of its own work, in a way that no analyzer sees.</summary>
[Feature]
public static partial class AddTwoCards
{
    public sealed record Command(BoardId Id, string First, string Second);

    static async Task<Decision<Board.Open>> Handle(
        Command command, [Load] Board.Open board, IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<AddCard.Handler>().Handle(new(command.Id, command.First), cancellationToken);
        return board.Add(command.Second);
    }
}

/// <summary>The same for a list of decisions, each of which commits on its own.</summary>
[Feature]
public static partial class AddTwoCardsToAll
{
    public sealed record Command(string Title, string First, string Second);

    static async Task<IEnumerable<Decision<Board.Open>>> Handle(
        Command command, [Load<Titled>(Max = 10)] IReadOnlyList<Board.Open> boards, IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<AddCard.Handler>().Handle(new(boards[0].Id, command.First), cancellationToken);
        return boards.Select(board => board.Add(command.Second));
    }
}

[Feature]
public static partial class QueueAndFail
{
    static Result Handle(IJobScheduler jobs, TimeProvider clock)
    {
        Remind.Enqueue(jobs, new Remind.Args("of nothing"), clock.GetUtcNow());
        throw new InvalidOperationException("After queuing a job.");
    }
}

[Job("remind")]
public static partial class Remind
{
    public sealed record Args(string What);

    static void Handle(Args args)
    {
    }
}

[Id]
public readonly partial record struct TimerId;

[Event("boards.timer_set")]
public sealed partial record TimerSet(TimerId TimerId);

/// <summary>Stays in one state while it is set again, and when its time is over.</summary>
[Workflow]
public closed partial record Timer(TimerId Id)
{
    [On]
    public static Decision<Running> Begin(TimerSet set) => new Running(set.TimerId, 1);

    public sealed partial record Running(TimerId Id, int Times) : Timer(Id)
    {
        [On]
        public Decision<Running> Again(TimerSet set) => this with { Times = Times + 1 };

        [On(After = "00:10:00")]
        public Decision<Running> Ring() => this with { Times = 0 };
    }
}

/// <summary>What the batch job decides. Each test supplies its own.</summary>
public sealed record BatchPlan(Func<IReadOnlyList<Board.Open>, IJobScheduler, IEnumerable<Decision<Board.Open>>> Decide);

[Job("batch")]
public static partial class Batch
{
    static Titled Which() => new("batch");

    static IEnumerable<Decision<Board.Open>> Handle(
        [Load<Titled>(Max = 10)] IReadOnlyList<Board.Open> boards, IJobScheduler jobs, BatchPlan plan) => plan.Decide(boards, jobs);
}

/// <summary>The columns move before or after their board is removed, depending on the order of the tuple.</summary>
[Feature]
public static partial class JoinBoards
{
    public sealed record Command(BoardId Id, BoardId From);

    static (Decision<Removed<Board.Open>>, Decision<Board.Open>) Handle(
        Command command, [Load(Key = "Id")] Board.Open board, [Load(Key = "From")] Board.Open other) => (other.Remove(), board.Take(other));
}

[Feature]
public static partial class JoinBoardsLast
{
    public sealed record Command(BoardId Id, BoardId From);

    static (Decision<Board.Open>, Decision<Removed<Board.Open>>) Handle(
        Command command, [Load(Key = "Id")] Board.Open board, [Load(Key = "From")] Board.Open other) => (board.Take(other), other.Remove());
}
