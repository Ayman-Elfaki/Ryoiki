using Restaurant.Guests.Contracts;

namespace Restaurant.Web;

public sealed record Persona(string Name, GuestId? Id, string Roles, string Description)
{
    public static readonly Persona Alice = new("Alice", Known('a'), "", "guest");

    public static readonly Persona Sam = new("Sam", Known('f'), "staff", "staff");

    public static IReadOnlyList<Persona> All { get; } =
    [
        Alice, new("Bob", Known('b'), "", "guest"), new("Chloe", Known('c'), "", "guest"), new("Dan", Known('d'), "", "guest"),
        Sam, new("Nobody", null, "", "not signed in"),
    ];

    public bool IsStaff => Roles == "staff";

    /// <summary>The host begins with the same guests.</summary>
    private static GuestId Known(char last) => GuestId.From(Guid.Parse($"0199b000-0000-7000-8000-00000000000{last}"));
}

/// <summary>Who uses this browser tab. A real application would sign in with a password.</summary>
public sealed class Session
{
    public Persona Current { get; private set; } = Persona.Alice;

    public event Func<Task>? Changed;

    public async Task SwitchTo(Persona persona)
    {
        Current = persona;
        foreach (var handler in Changed?.GetInvocationList().Cast<Func<Task>>() ?? [])
        {
            await handler();
        }
    }
}
