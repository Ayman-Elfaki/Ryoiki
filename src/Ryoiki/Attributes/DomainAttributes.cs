namespace Ryoiki;

/// <summary>A strongly typed identity backed by a version 7 GUID. Goes on a <c>readonly partial record struct</c>.</summary>
[AttributeUsage(AttributeTargets.Struct)]
public sealed class IdAttribute : Attribute;

/// <summary>A validated single-value type. Goes on a <c>sealed partial record</c> without a primary constructor.</summary>
/// <typeparam name="T">The primitive that is stored and sent over the wire.</typeparam>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ValueAttribute<T> : ValueAttribute;

/// <summary>The rules of a <see cref="ValueAttribute{T}"/>, whatever its primitive.</summary>
public abstract class ValueAttribute : Attribute
{
    private protected ValueAttribute()
    {
    }

    /// <summary>Minimum text length after trimming. Text is never blank unless this is set to 0.</summary>
    public int MinLength { get; set; } = 1;

    /// <summary>Maximum text length. Also becomes the column length.</summary>
    public int MaxLength { get; set; }

    /// <summary>A regular expression the text must match.</summary>
    public string? Pattern { get; set; }

    /// <summary>
    /// Smallest allowed number. An attribute can only hold it as a double, which rounds what has more than 15 digits. Implement
    /// <c>Check</c> for such a bound.
    /// </summary>
    public double Min { get; set; } = double.NegativeInfinity;

    /// <summary>Largest allowed number. See <see cref="Min"/> for very long ones.</summary>
    public double Max { get; set; } = double.PositiveInfinity;
}

/// <summary>A child of an aggregate with its own identity. Its first property must be an <c>[Id]</c> named <c>Id</c>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EntityAttribute : Attribute;

/// <summary>
/// Goes on a record without an identity that states or entities hold, such as the address of an order. It is stored in columns of its own, such
/// as <c>address_city</c>, so queries and specifications can look into it. Any other record is one JSON column. It can hold IDs, values, enums
/// and simple types, and at least one of them must always be there. In a list, an event or the arguments of a job it is JSON all the same.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ColumnsAttribute : Attribute;

/// <summary>
/// A consistency boundary. Goes on a <c>closed partial record</c>; each lifecycle state is a sealed record nested in it
/// and deriving from it. Static methods returning <see cref="Decision{T}"/> are factories, instance ones are transitions.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AggregateAttribute : Attribute
{
    /// <summary>
    /// Whether its row says when it was created and last changed, as <c>CreatedAt</c> and <c>UpdatedAt</c>. Queries can use them.
    /// Decisions do not see them: a time that a rule depends on belongs in the state.
    /// </summary>
    public bool Stamped { get; set; }
}

/// <summary>A long-running, event-driven process: an aggregate whose transitions are triggered by <see cref="OnAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class WorkflowAttribute : Attribute
{
    /// <summary>
    /// Whether every step is kept in a table of its own, such as <c>shipping_history</c>: which event or timeout led from which state to
    /// which, and when. Queries find it in <c>Reads</c>. It is deleted together with the workflow.
    /// </summary>
    public bool History { get; set; }

    /// <summary>
    /// How long a workflow is kept after it has ended, such as "30.00:00:00". It has ended once nothing leads out of its state any more.
    /// Without it, workflows are kept forever.
    /// </summary>
    public string? KeepEnded { get; set; }
}

/// <summary>Something that happened. The name is the stable wire name and must never change once published.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EventAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public int Version { get; set; } = 1;

    /// <summary>
    /// The property that says what the event is about, such as the ID of an order. Of the events of one module with the same key, each is
    /// handled only after those before it are done or given up. The type of the property counts as part of the key.
    /// </summary>
    public string? Key { get; set; }
}

/// <summary>
/// A named rule about one state, usable in SQL and in memory. The type declares
/// <c>Expression&lt;Func&lt;TState, bool&gt;&gt; Criteria()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SpecificationAttribute : Attribute;
