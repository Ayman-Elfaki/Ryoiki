namespace Ryoiki;

/// <summary>
/// An aggregate that will no longer exist, as it was last. <c>Decision&lt;Removed&lt;Order.Draft&gt;&gt;</c> deletes it and saves
/// the events that say so. Made by the aggregate itself with <see cref="DecisionExtensions.AsRemoved{T}"/>.
/// </summary>
public sealed class Removed<T> where T : class
{
    internal Removed(T state) => State = state;

    public T State { get; }
}
