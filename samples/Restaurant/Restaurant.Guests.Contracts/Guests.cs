using Ryoiki;

namespace Restaurant.Guests.Contracts;

/// <summary>The same as the ID of the signed-in user.</summary>
[Id]
public readonly partial record struct GuestId;

[Value<string>(MaxLength = 80)]
public sealed partial record GuestName;

/// <param name="IsWelcome">False for someone who has not come too often.</param>
public sealed record GuestItem(GuestName Name, bool IsWelcome);

/// <summary>What other modules may ask about a guest.</summary>
public interface IGuestLookup
{
    Task<GuestItem?> Find(GuestId id, CancellationToken cancellationToken);
}

/// <summary>Whoever works here. Every module has something that only they may do.</summary>
public sealed class Staff : IPolicy
{
    public static bool Includes(ICurrentUser user) => user.HasClaim("role", "staff");

    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(Includes(user));
}
