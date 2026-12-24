namespace Ryoiki;

/// <summary>
/// Any number of decisions that a handler wants to be saved in one commit, or not at all. A plain list of decisions commits one
/// by one instead. Made with <see cref="DecisionExtensions.AllOrNothing{T}"/>.
/// </summary>
public sealed class AllOrNothing<T> where T : class
{
    internal AllOrNothing(IReadOnlyList<Decision<T>> decisions) => Decisions = decisions;

    public IReadOnlyList<Decision<T>> Decisions { get; }

    public static implicit operator AllOrNothing<T>(Error error) => new([error]);
}
