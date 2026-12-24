using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Ryoiki;

/// <summary>
/// A property that a request may leave out, which is something else than setting it to null. A message made of them is what JSON
/// Merge Patch (RFC 7396) sends. Null is only accepted if <typeparamref name="T"/> allows it.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly struct Change<T>(T value) : IEquatable<Change<T>>
{
    private readonly T _value = value;

    /// <summary>Whether the request says anything about it.</summary>
    public bool IsGiven { get; } = true;

    /// <summary>The new value, if there is one.</summary>
    public bool TryGet([MaybeNullWhen(false)] out T value)
    {
        value = _value;
        return IsGiven;
    }

    /// <summary>The new value, or what was there before.</summary>
    public T Or(T current) => IsGiven ? _value : current;

    public bool Equals(Change<T> other) => IsGiven == other.IsGiven && EqualityComparer<T>.Default.Equals(_value, other._value);

    public override bool Equals(object? obj) => obj is Change<T> other && Equals(other);

    public override int GetHashCode() => IsGiven ? HashCode.Combine(_value) : 0;

    public override string ToString() => IsGiven ? _value?.ToString() ?? "null" : "unchanged";

    public static implicit operator Change<T>(T value) => new(value);

    public static bool operator ==(Change<T> left, Change<T> right) => left.Equals(right);

    public static bool operator !=(Change<T> left, Change<T> right) => !left.Equals(right);
}
