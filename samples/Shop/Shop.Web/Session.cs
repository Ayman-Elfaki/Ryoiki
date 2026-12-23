using Shop.Orders.Contracts;

namespace Shop.Web;

public sealed record Persona(string Name, CustomerId? Id, string Roles, string Description)
{
    public static readonly Persona Alice = new("Alice", Known("0199a000-0000-7000-8000-00000000000a"), "", "customer");

    public static readonly Persona Bob = new("Bob", Known("0199a000-0000-7000-8000-00000000000b"), "", "customer");

    public static readonly Persona Sam = new("Sam", Known("0199a000-0000-7000-8000-00000000000c"), "staff", "staff");

    public static readonly Persona Mia = new("Mia", Known("0199a000-0000-7000-8000-00000000000d"), "staff,manager", "manager");

    public static readonly Persona Nobody = new("Nobody", null, "", "not signed in");

    public static IReadOnlyList<Persona> All { get; } = [Alice, Bob, Sam, Mia, Nobody];

    /// <summary>Someone without a history, for an experiment.</summary>
    public static Persona Stranger() => new("Someone new", CustomerId.New(), "", "customer");

    private static CustomerId Known(string id) => CustomerId.From(Guid.Parse(id));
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
