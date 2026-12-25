using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Ryoiki;

namespace Boards;

// What a request and a response can look like besides JSON.

public enum Tone
{
    Calm,
    Loud,
}

/// <summary>Takes something from everywhere at once.</summary>
[Feature(Verb.Post, "/mirror/{id}"), Public]
public static partial class Mirror
{
    public sealed record Command(
        BoardId Id,
        [Header("X-Tenant")] Label Tenant,
        [Cookie("theme")] Tone? Theme,
        string Text,
        [Header("X-Tags")] IReadOnlyList<int>? Tags = null,
        [property: Header("X-Tone")] Tone Tone = Tone.Calm);

    public sealed record Response(string Tenant, Tone? Theme, string Text, string Tags, Tone Tone);

    static Response Handle(Command command) => new(command.Tenant.Value, command.Theme, command.Text, string.Join('+', command.Tags ?? []), command.Tone);
}

[Value<string>(MinLength = 3)]
public sealed partial record Label;

[Feature(Verb.Get, "/peek"), Public]
public static partial class Peek
{
    public sealed record Query([Header("X-Tenant")] string? Tenant, [Header("Accept-Language")] IReadOnlyList<string> Languages);

    static string Handle(Query query) => $"{query.Tenant ?? "nobody"}: {string.Join('|', query.Languages)}";
}

/// <summary>A form without files, from a browser.</summary>
[Feature(Verb.Post, "/guestbook/{id}", Form = true), Public]
public static partial class SignGuestbook
{
    public sealed record Command(BoardId Id, string Name, int? Age, IReadOnlyList<Tone>? Tones, DateOnly? Born, string Greeting = "Hello");

    static string Handle(Command command) =>
        $"{command.Greeting} {command.Name} {command.Age?.ToString() ?? "?"} {string.Join('+', command.Tones ?? [])} {command.Born:yyyy}";
}

/// <summary>For programs, which have no cookies that someone could abuse.</summary>
[Feature(Verb.Post, "/pictures"), Public, RequireAntiforgeryToken(required: false)]
public static partial class Upload
{
    public sealed record Command(string Title, IFormFile Picture, IFormFile? Thumbnail, IReadOnlyList<IFormFile>? Others);

    public sealed record Response(string Title, string Picture, string? Thumbnail, int Others);

    static async Task<Response> Handle(Command command, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(command.Picture.OpenReadStream());
        return new(command.Title, $"{command.Picture.FileName}={await reader.ReadToEndAsync(cancellationToken)}", command.Thumbnail?.FileName, command.Others?.Count ?? 0);
    }
}

/// <summary>The same file sent again is not a second one.</summary>
[Feature(Verb.Post, "/tickets/scans", Idempotent = true), Require<SignedIn>, RequireAntiforgeryToken(required: false)]
public static partial class ScanTicket
{
    public sealed record Command(string Title, IFormFile Scan);

    static Decision<Ticket.Open> Handle(Command command) => Ticket.Buy(TicketId.New(), $"{command.Title} {command.Scan.Length}");

    static Created<string> Respond(Ticket.Open ticket) => new($"/tickets/{ticket.Id}", ticket.Title);
}

/// <summary>The signature is about the bytes, so nothing may change them on their way.</summary>
[Feature(Verb.Post, "/hooks/{source}"), Public, Consumes("application/json")]
public static partial class ReceiveHook
{
    public sealed record Command(string Source, [Header("X-Signature")] string Signature, [RawBody] byte[] Body, bool Loud = false);

    static Result<string> Handle(Command command) => Convert.ToHexString(HMACSHA256.HashData("secret"u8, command.Body)) == command.Signature
        ? $"{command.Source} {command.Body.Length} {command.Loud}"
        : new Error.Forbidden();
}

[Feature(Verb.Put, "/notes"), Public]
public static partial class WriteNote
{
    public sealed record Command([RawBody] string? Text);

    static string Handle(Command command) => command.Text ?? "nothing";
}

[Feature(Verb.Post, "/sums"), Public]
public static partial class Sum
{
    public sealed record Command([RawBody] Stream Body);

    static async Task<string> Handle(Command command, CancellationToken cancellationToken) =>
        Convert.ToHexString(await SHA256.HashDataAsync(command.Body, cancellationToken));
}

/// <summary>A file that is small enough for memory, and one that is read while it is sent.</summary>
[Feature(Verb.Get, "/files/{name}"), Require<SignedIn>, Produces("text/plain", "application/pdf")]
public static partial class Download
{
    public static readonly DateTimeOffset Changed = new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero);

    public sealed record Query(string Name);

    static Result<FileAnswer> Handle(Query query, Wire wire) => query.Name switch
    {
        "digits" => FileAnswer.From("0123456789"u8.ToArray(), "text/plain") with { ETag = "v 1" },
        "report" => FileAnswer.From("%PDF"u8.ToArray(), "application/pdf", "Bericht März.pdf"),
        "stream" => FileAnswer.From(new Reel(wire, canSeek: true), "text/plain") with { LastModified = Changed },
        "live" => FileAnswer.From(new Reel(wire, canSeek: false), "text/plain"),
        _ => new Error.NotFound("file"),
    };

    private sealed class Reel(Wire wire, bool canSeek) : MemoryStream("0123456789"u8.ToArray())
    {
        public override bool CanSeek => canSeek;

        protected override void Dispose(bool disposing)
        {
            wire.IsClosed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>Without another content type it is a file of any kind.</summary>
[Feature(Verb.Query, "/files"), Public]
public static partial class Pack
{
    public sealed record Query(IReadOnlyList<string> Names);

    static FileAnswer Handle(Query query) => FileAnswer.From(Encoding.UTF8.GetBytes(string.Join('+', query.Names)), "application/x-pack") with { ETag = "1" };
}

/// <summary>What a test sends through a response.</summary>
public sealed class Wire
{
    public Channel<string> Items { get; } = Channel.CreateUnbounded<string>();

    public bool IsClosed { get; set; }

    public async IAsyncEnumerable<string> Read([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (var item in Items.Reader.ReadAllAsync(cancellationToken))
            {
                yield return item switch
                {
                    "denied" => throw new AccessDeniedException(),
                    "broken" => throw new InvalidOperationException("Broken."),
                    _ => item,
                };
            }
        }
        finally
        {
            IsClosed = true;
        }
    }
}

public sealed record Tick(string Text, Tone Tone = Tone.Loud);

[Feature(Verb.Get, "/ticks", Stream = StreamFormat.JsonLines), Public]
public static partial class Ticks
{
    static async IAsyncEnumerable<Tick> Handle(Wire wire, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var text in wire.Read(cancellationToken))
        {
            yield return new(text);
        }
    }
}

/// <summary>Without the attribute it is an array, as anywhere else in ASP.NET Core.</summary>
[Feature(Verb.Get, "/ticks/all"), Public]
public static partial class AllTicks
{
    static IAsyncEnumerable<string> Handle(Wire wire, CancellationToken cancellationToken) => wire.Read(cancellationToken);
}

[Feature(Verb.Get, "/ticks/{name}", Stream = StreamFormat.ServerSentEvents), Public]
public static partial class NamedTicks
{
    public sealed record Query(string Name);

    static Result<IAsyncEnumerable<Tick>> Handle(Query query, Wire wire, CancellationToken cancellationToken) => query.Name == "none"
        ? new Error.NotFound("ticks")
        : new Result<IAsyncEnumerable<Tick>>(Read(query.Name, wire, cancellationToken));

    private static async IAsyncEnumerable<Tick> Read(string name, Wire wire, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var text in wire.Read(cancellationToken))
        {
            yield return new($"{name} {text}");
        }
    }
}

[Feature(Verb.Get, "/news", Stream = StreamFormat.ServerSentEvents), Public]
public static partial class News
{
    public sealed record Query([Header("Last-Event-ID")] string? After);

    static async IAsyncEnumerable<SseItem<string>> Handle(Query query, Wire wire, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var text in wire.Read(cancellationToken))
        {
            yield return new(text, "headline") { EventId = $"{query.After ?? "0"}+1", ReconnectionInterval = TimeSpan.FromSeconds(3) };
        }
    }
}

[Feature(Verb.Post, "/tickets/orders", Idempotent = true), Require<SignedIn>]
public static partial class OrderTicket
{
    public sealed record Command(string Title);

    public sealed record Response(string Title, [ETag] int Length);

    static Decision<Ticket.Open> Handle(Command command) => Ticket.Buy(TicketId.New(), command.Title);

    static Created<Response> Respond(Ticket.Open ticket) => new($"/tickets/{ticket.Id}", new(ticket.Title, ticket.Title.Length));
}

/// <summary>Begins something, and says where to look, if there is a place.</summary>
[Feature(Verb.Post, "/work"), Public]
public static partial class BeginWork
{
    public sealed record Command(string? Where);

    static Result<Accepted> Handle(Command command) => command.Where == "nowhere" ? new Error.NotFound("place") : new Accepted(command.Where);
}

[Feature(Verb.Post, "/work/{name}/parts"), Public]
public static partial class BeginPart
{
    public sealed record Command(string Name);

    static Accepted<string> Handle(Command command) => new($"/work/{command.Name}", "begun");
}

[Feature(Verb.Post, "/places"), Public]
public static partial class OpenPlace
{
    static Created Handle() => new("https://example.com/places/1");
}

/// <summary>Changes what the request names, and nothing else.</summary>
[Feature(Verb.Patch, "/profiles/{id}"), Public]
public static partial class PatchProfile
{
    public sealed record Command(BoardId Id, Change<string> Name, Change<string?> Note, Change<int?> Age, Change<Tone> Tone, Change<IReadOnlyList<int>> Numbers, Address? Address);

    public sealed record Address(Change<Label> Street, Change<Label?> City);

    static string Handle(Command command)
    {
        var text = new StringBuilder($"{command.Name} {command.Note} {command.Age} {command.Tone}");
        if (command.Numbers.TryGet(out var numbers))
        {
            text.Append(' ').AppendJoin('+', numbers);
        }

        return command.Address is { } address ? $"{text} {address.Street.Or(null!)?.Value} {address.City.IsGiven}" : text.ToString();
    }
}
