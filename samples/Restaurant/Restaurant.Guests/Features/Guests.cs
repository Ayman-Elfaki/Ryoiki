using Microsoft.EntityFrameworkCore;
using Restaurant.Guests.Contracts;
using Restaurant.Guests.Domain;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Guests.Features;

/// <summary>
/// Has no ID, because everyone can only register themselves. If it is there already, the database says so.
/// </summary>
[Feature(Verb.Post, "/guests/me"), Require<SignedIn>]
public static partial class Register
{
    public sealed partial record Command(GuestName Name, Email Email);

    static Decision<Guest.Welcome> Handle(Command command, ICurrentUser user) => Guest.Register(user.Id<GuestId>(), command.Name, command.Email);
}

/// <summary>For the host, which begins with a few regulars.</summary>
[Feature]
public static partial class ImportGuest
{
    public sealed partial record Command(GuestId Id, GuestName Name, Email Email);

    static Decision<Guest.Welcome> Handle(Command command) => Guest.Register(command.Id, command.Name, command.Email);
}

[Specification]
public sealed partial record IsGuest(GuestId Guest)
{
    private System.Linq.Expressions.Expression<Func<Guest.Welcome, bool>> Criteria() => guest => guest.Id == Guest;
}

/// <summary>
/// What the request leaves out stays as it is, and <c>"wishes": null</c> removes the wishes. Without <see cref="Change{T}"/> both would be null.
/// </summary>
[Feature(Verb.Patch, "/guests/me"), Require<SignedIn>]
public static partial class EditProfile
{
    public sealed partial record Command(Change<GuestName> Name, Change<Email> Email, Change<Wishes?> Wishes);

    static IsGuest Me(ICurrentUser user) => new(user.Id<GuestId>());

    static Decision<Guest.Welcome> Handle(Command command, [Load<IsGuest>] Guest.Welcome guest) =>
        guest.Edit(command.Name.Or(guest.Name), command.Email.Or(guest.Email), command.Wishes.Or(guest.Wishes));
}

[Feature(Verb.Get, "/guests/me"), Require<SignedIn>]
public static partial class GetProfile
{
    public sealed record Response(GuestId Id, GuestName Name, Email Email, Wishes? Wishes, int Missed, bool IsWelcome);

    static async Task<Result<Response>> Handle(ICurrentUser user, GuestsDb.Reads reads, CancellationToken cancellationToken)
    {
        var me = user.Id<GuestId>();
        return await reads.Guests.Where(row => row.Id == me)
            .Select(row => new Response(row.Id, row.Name, row.Email, row.Wishes, row.Missed ?? Guest.Patience, row.State == nameof(Guest.Welcome)))
            .SingleOrDefaultAsync(cancellationToken) is { } guest ? guest : new Error.NotFound("guest");
    }
}

[Feature(Verb.Get, "/guests/me/messages"), Require<SignedIn>]
public static partial class ListMessages
{
    public sealed partial record Query(Cursor? Cursor, int Size = 20);

    public sealed record Item(MessageId Id, string Text, DateTimeOffset At);

    static Task<Result<Page<Item>>> Handle(Query query, ICurrentUser user, GuestsDb.Reads reads, CancellationToken cancellationToken)
    {
        var me = user.Id<GuestId>();
        return reads.Messages.Where(row => row.Guest == me).OrderByDescending(row => row.At).ToPage(
            query.Cursor, query.Size, row => new Item(row.Id, row.Text, row.At), cancellationToken: cancellationToken);
    }
}

/// <summary>What the staff should know about the guests of an evening.</summary>
[Feature(Verb.Get, "/guests"), Require<Staff>]
public static partial class ListGuests
{
    public sealed partial record Query(Cursor? Cursor, int Size = 50);

    public sealed record Item(GuestId Id, GuestName Name, Wishes? Wishes, int Missed, bool IsWelcome);

    static Task<Result<Page<Item>>> Handle(Query query, GuestsDb.Reads reads, CancellationToken cancellationToken) =>
        reads.Guests.OrderBy(row => row.Name).ToPage(
            query.Cursor,
            query.Size,
            row => new Item(row.Id, row.Name, row.Wishes, row.Missed ?? Guest.Patience, row.State == nameof(Guest.Welcome)),
            cancellationToken: cancellationToken);
}

[Feature(Verb.Post, "/guests/{id}/forgive"), Require<Staff>]
public static partial class ForgiveGuest
{
    public sealed partial record Command(GuestId Id);

    static Decision<Guest.Welcome> Handle(Command command, [Load] Guest.Barred guest) => guest.Forgive();
}
