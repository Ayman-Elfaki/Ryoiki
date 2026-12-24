namespace Ryoiki;

/// <summary>
/// What an aggregate decided: a new state together with the events that explain it, or an error. Only aggregates and
/// workflows may turn a bare state into a decision (RYK001), so events cannot be lost on the way to the store.
/// </summary>
public closed record Decision<T> where T : class
{
    public sealed record Accepted(T State, IReadOnlyList<IEvent> Events) : Decision<T>;

    public sealed record Rejected(Error Error) : Decision<T>;

    public static implicit operator Decision<T>(T state) => new Accepted(state, []);

    public static implicit operator Decision<T>(Error error) => new Rejected(error);

    /// <summary>Adds an event to an accepted decision.</summary>
    public Decision<T> Raise(IEvent @event) => this switch
    {
        Accepted accepted => new Accepted(accepted.State, [.. accepted.Events, @event]),
        Rejected rejected => rejected,
    };

    /// <summary>Runs a further transition, keeping the events of both.</summary>
    public Decision<TNext> Then<TNext>(Func<T, Decision<TNext>> next) where TNext : class => this switch
    {
        Accepted accepted => next(accepted.State) switch
        {
            Decision<TNext>.Accepted following =>
                new Decision<TNext>.Accepted(following.State, [.. accepted.Events, .. following.Events]),
            Decision<TNext>.Rejected rejected => rejected,
        },
        Rejected rejected => new Decision<TNext>.Rejected(rejected.Error),
    };

    /// <summary>Views the decision as one about a base type, for transitions with several outcomes.</summary>
    public Decision<TBase> As<TBase>() where TBase : class => this switch
    {
        Accepted { State: TBase state } accepted => new Decision<TBase>.Accepted(state, accepted.Events),
        Accepted => throw new InvalidCastException($"{typeof(T)} is not a {typeof(TBase)}."),
        Rejected rejected => new Decision<TBase>.Rejected(rejected.Error),
    };
}

public static class DecisionExtensions
{
    /// <summary>Accepts this state and raises an event. Only valid inside the owning aggregate.</summary>
    public static Decision<T> Raise<T>(this T state, IEvent @event) where T : class, IState =>
        new Decision<T>.Accepted(state, [@event]);

    /// <summary>Decides that this aggregate is deleted, with everything in it. Only valid inside the owning aggregate.</summary>
    public static Decision<Removed<T>> AsRemoved<T>(this T state) where T : class, IEntity =>
        new Decision<Removed<T>>.Accepted(new Removed<T>(state), []);

    /// <summary>Has a handler save all of these decisions in one commit. If one is rejected, none is saved.</summary>
    public static AllOrNothing<T> AllOrNothing<T>(this IEnumerable<Decision<T>> decisions) where T : class => new([.. decisions]);
}
