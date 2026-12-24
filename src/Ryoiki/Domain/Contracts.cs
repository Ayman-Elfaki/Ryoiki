using System.ComponentModel;

namespace Ryoiki;

/// <summary>Implemented by generated code for <see cref="IdAttribute"/> types.</summary>
public interface IId<TSelf> where TSelf : struct, IId<TSelf>
{
    Guid Value { get; }

    /// <summary>Wraps a non-empty GUID.</summary>
    static abstract TSelf From(Guid value);
}

/// <summary>Implemented by generated code for <see cref="ValueAttribute{T}"/> types.</summary>
public interface IValue<TSelf, TPrimitive>
    where TSelf : class, IValue<TSelf, TPrimitive>
    where TPrimitive : notnull
{
    TPrimitive Value { get; }

    /// <summary>The only way for application code to obtain a value.</summary>
    static abstract Result<TSelf> Parse(TPrimitive? value);

    /// <summary>Restores a stored value without validating it, so tightened rules never make old data unreadable.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    static abstract TSelf Rehydrate(TPrimitive value);
}

/// <summary>Anything with an identity. Implemented by generated code.</summary>
public interface IEntity
{
    /// <summary>The raw identity, used by collections and persistence.</summary>
    Guid Key { get; }
}

/// <summary>Implemented by generated code for aggregates and workflows.</summary>
public interface IAggregate<TId> : IEntity where TId : struct, IId<TId>
{
    TId Id { get; }
}

/// <summary>Marks the lifecycle states of an aggregate. Implemented by generated code.</summary>
public interface IState;

/// <summary>Something that happened. Implemented by generated code for <see cref="EventAttribute"/> types.</summary>
public interface IEvent
{
    string EventName { get; }

    int EventVersion { get; }

    /// <summary>What the event is about, if those with the same key have to be handled in order. See <see cref="EventAttribute.Key"/>.</summary>
    string? EventKey => null;
}
