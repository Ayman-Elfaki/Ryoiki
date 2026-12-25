using Microsoft.AspNetCore.OutputCaching;
using Microsoft.EntityFrameworkCore;
using Ryoiki;

namespace Boards;

// What HTTP says about repeated requests and versions.

[Id]
public readonly partial record struct TicketId;

[Aggregate]
public closed partial record Ticket(TicketId Id)
{
    public static Decision<Open> Buy(TicketId id, string title) => title == "sold out" ? new DomainError("ticket.sold_out", "None are left.") : new Open(id, title);

    public sealed partial record Open(TicketId Id, string Title) : Ticket(Id)
    {
        public Decision<Open> Rename(string title) => this with { Title = title };

        public Decision<Used> Use() => new Used(Id, Title);
    }

    public sealed partial record Used(TicketId Id, string Title) : Ticket(Id);
}

/// <summary>Would sell a second one if the request came again.</summary>
[Feature(Verb.Post, "/tickets", Idempotent = true), Require<SignedIn>]
public static partial class BuyTicket
{
    public sealed record Command(string Title, int Row = 1);

    public sealed record Response(TicketId Id, string Title);

    static async Task<Decision<Ticket.Open>> Handle(Command command, Pause pause)
    {
        await pause.Reached();
        return Ticket.Buy(TicketId.New(), command.Title);
    }

    static Response Respond(Ticket.Open ticket) => new(ticket.Id, ticket.Title);
}

/// <summary>Would fail if the request came again, because the ticket is used by then.</summary>
[Feature(Verb.Post, "/tickets/{id}/use", Idempotent = true, KeepFor = "02:00:00"), Require<SignedIn>]
public static partial class UseTicket
{
    public sealed record Command(TicketId Id);

    static async Task<Decision<Ticket.Used>> Handle(Command command, [Load] Ticket.Open ticket, Pause pause)
    {
        await pause.Reached();
        return ticket.Use();
    }
}

/// <summary>The same, but starts over when someone else was faster.</summary>
[Feature(Verb.Delete, "/tickets/{id}", Idempotent = true, RetryOnConflict = 3), Require<SignedIn>]
public static partial class ReturnTicket
{
    public sealed record Command(TicketId Id);

    static async Task<Decision<Ticket.Used>> Handle(Command command, [Load] Ticket.Open ticket, Pause pause)
    {
        await pause.Reached();
        return ticket.Use();
    }
}

/// <summary>Answers with a result of its own, and with two decisions.</summary>
[Feature(Verb.Post, "/tickets/pairs", Idempotent = true), Require<SignedIn>]
public static partial class BuyPair
{
    public sealed record Command(string One, string Other);

    static (Decision<Ticket.Open>, Decision<Ticket.Open>) Handle(Command command) =>
        (Ticket.Buy(TicketId.New(), command.One), Ticket.Buy(TicketId.New(), command.Other));

    static IReadOnlyList<TicketId> Respond(Ticket.Open one, Ticket.Open other) => [one.Id, other.Id];
}

[Feature(Verb.Post, "/tickets/draws", Idempotent = true), Require<SignedIn>]
public static partial class DrawTicket
{
    public sealed record Command(int Most);

    static Result<string> Handle(Command command) => command.Most > 0 ? $"{Guid.NewGuid()}" : new DomainError("draw.none", "Nothing to draw from.");
}

[Feature(Verb.Get, "/tickets/{id}"), Public]
public static partial class GetTicket
{
    public sealed record Query(TicketId Id);

    public sealed record Response(string Title, [ETag] long Version);

    static async Task<Result<Response>> Handle(Query query, BoardsDb.Reads reads, CancellationToken cancellationToken) =>
        await reads.Tickets.Where(row => row.Id == query.Id).Select(row => new Response(row.Title, row.Version)).SingleOrDefaultAsync(cancellationToken)
            is { } found ? found : new Error.NotFound("ticket");
}

/// <summary>A tag need not be a version, and there need not be one.</summary>
[Feature(Verb.Get, "/tags"), Public]
public static partial class Tagged
{
    public sealed record Query(string? Tag);

    public sealed record Response([property: ETag] string? Tag);

    static Response Handle(Query query) => new(query.Tag);
}

/// <summary>Whoever does not say what they have seen overwrites whatever is there.</summary>
[Feature(Verb.Put, "/tickets/{id}/title", ValidateOnly = true), Require<SignedIn>]
public static partial class RenameTicket
{
    public sealed record Command(TicketId Id, string Title, long? Version = null);

    static IEnumerable<Violation> Validate(Command command) => command.Title.Length == 0 ? [new Violation("title", "Must not be empty.")] : [];

    static Decision<Ticket.Open> Handle(Command command, [Load(IfMatch = nameof(Command.Version))] Ticket.Open ticket) => ticket.Rename(command.Title);
}

/// <summary>Whoever does not say what they have seen can only create one.</summary>
[Feature(Verb.Put, "/tickets/{id}"), Require<SignedIn>]
public static partial class SaveTicket
{
    public sealed record Command(TicketId Id, string Title, long? Version);

    static Decision<Ticket.Open> Handle(Command command, [Load(IfMatch = nameof(Command.Version))] Ticket.Open? ticket) =>
        ticket is null ? Ticket.Buy(command.Id, command.Title) : ticket.Rename(command.Title);
}

/// <summary>Everybody has to say it.</summary>
[Feature(Verb.Post, "/tickets/{id}/swap", Idempotent = true, ValidateOnly = true), Require<SignedIn>]
public static partial class SwapTicket
{
    public sealed record Command(TicketId Id, string Title, long Version);

    public sealed record Response(string Title);

    static Decision<Ticket.Open> Handle(Command command, [Load(IfMatch = nameof(Command.Version))] Ticket.Open ticket) => ticket.Rename(command.Title);

    static Response Respond(Ticket.Open ticket) => new(ticket.Title);
}

/// <summary>Asks for too much to put it into an address. Kept answers would have to know the body.</summary>
[Feature(Verb.Query, "/tickets/{state}/search"), Public, OutputCache(Duration = 60)]
public static partial class FindTickets
{
    public sealed record Titles(IReadOnlyList<string> AnyOf);

    public sealed record Query(string State, Titles Titles, [Header("X-Limit")] int Limit = 10);

    public sealed record Response(IReadOnlyList<string> Found, [property: ETag] string Version);

    static async Task<Result<Response>> Handle(Query query, BoardsDb.Reads reads, CancellationToken cancellationToken)
    {
        if (query.State != "open")
        {
            return new Error.NotFound("state");
        }

        var titles = query.Titles.AnyOf;
        var found = await reads.Tickets.Where(row => titles.Contains(row.Title)).OrderBy(row => row.Title).Take(query.Limit)
            .Select(row => new { row.Title, row.Version }).ToListAsync(cancellationToken);
        return new Response([.. found.Select(row => row.Title)], string.Join('-', found.Select(row => $"{row.Title}.{row.Version}")));
    }
}

/// <summary>Reads what it is sent as it is, and has the name of a message that could also write.</summary>
[Feature(Verb.Query, "/lengths"), Public]
public static partial class Measure
{
    public sealed record Command([RawBody] string Text);

    static int Handle(Command command) => command.Text.Length;
}
