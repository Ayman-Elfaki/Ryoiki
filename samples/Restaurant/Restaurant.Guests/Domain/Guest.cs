using Restaurant.Guests.Contracts;
using Ryoiki;

namespace Restaurant.Guests.Domain;

[Value<string>(MaxLength = 200, Pattern = @"^[^@\s]+@[^@\s]+$")]
public sealed partial record Email;

/// <summary>What the kitchen should know, such as an allergy.</summary>
[Value<string>(MaxLength = 300)]
public sealed partial record Wishes;

/// <summary>Someone with an account. Whoever does not come three times cannot reserve any more until the staff forgives them.</summary>
[Aggregate]
public closed partial record Guest(GuestId Id)
{
    public const int Patience = 3;

    public static Decision<Welcome> Register(GuestId id, GuestName name, Email email) => new Welcome(id, name, email, null, 0);

    public sealed partial record Welcome(GuestId Id, GuestName Name, Email Email, Wishes? Wishes, int Missed) : Guest(Id)
    {
        public Decision<Welcome> Edit(GuestName name, Email email, Wishes? wishes) => this with { Name = name, Email = email, Wishes = wishes };

        /// <summary>The last time leads to another state, so the decision is about any guest.</summary>
        public Decision<Guest> Miss(DateTimeOffset at) =>
            Missed + 1 < Patience ? this with { Missed = Missed + 1 } : new Barred(Id, Name, Email, Wishes, at);
    }

    public sealed partial record Barred(GuestId Id, GuestName Name, Email Email, Wishes? Wishes, DateTimeOffset Since) : Guest(Id)
    {
        /// <summary>There may be more visits from before.</summary>
        public Decision<Barred> Miss() => this;

        public Decision<Welcome> Forgive() => new Welcome(Id, Name, Email, Wishes, 0);
    }
}

[Id]
public readonly partial record struct MessageId;

/// <summary>A mail to a guest. A real application would send it. This one keeps it, so that the web app can show it.</summary>
[Aggregate]
public closed partial record Message(MessageId Id)
{
    public static Decision<Sent> Send(GuestId guest, string text, DateTimeOffset at) => new Sent(MessageId.New(), guest, text, at);

    public sealed partial record Sent(MessageId Id, GuestId Guest, string Text, DateTimeOffset At) : Message(Id);
}
