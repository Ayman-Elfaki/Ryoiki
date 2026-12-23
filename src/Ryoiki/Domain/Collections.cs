using System.Collections;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Ryoiki;

/// <summary>An immutable, ordered list of entities that never holds two with the same identity.</summary>
[JsonConverter(typeof(CollectionJsonConverter))]
[CollectionBuilder(typeof(EntityList), nameof(EntityList.Create))]
public sealed class EntityList<T> : IReadOnlyList<T>, IEquatable<EntityList<T>> where T : class, IEntity
{
    private readonly ImmutableArray<T> _items;

    internal EntityList(ImmutableArray<T> items) => _items = items;

    public static EntityList<T> Empty { get; } = new([]);

    public int Count => _items.Length;

    public T this[int index] => _items[index];

    /// <summary>Adds the entity, or replaces the one with the same identity in place.</summary>
    public EntityList<T> With(T entity)
    {
        var index = IndexOf(entity.Key);
        return new(index < 0 ? _items.Add(entity) : _items.SetItem(index, entity));
    }

    /// <summary>Removes the entity with this identity, if present.</summary>
    public EntityList<T> Without<TId>(TId id) where TId : struct, IId<TId>
    {
        var index = IndexOf(id.Value);
        return index < 0 ? this : new(_items.RemoveAt(index));
    }

    public T? Find<TId>(TId id) where TId : struct, IId<TId> => IndexOf(id.Value) is var i and >= 0 ? _items[i] : null;

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(EntityList<T>? other) => other is not null && _items.AsSpan().SequenceEqual(other._items.AsSpan());

    public override bool Equals(object? obj) => Equals(obj as EntityList<T>);

    public override int GetHashCode() => Sequence.Hash(_items);

    public override string ToString() => $"[{string.Join(", ", _items)}]";

    private int IndexOf(Guid key)
    {
        for (var i = 0; i < _items.Length; i++)
        {
            if (_items[i].Key == key)
            {
                return i;
            }
        }

        return -1;
    }
}

public static class EntityList
{
    /// <summary>Builds a list; when an identity repeats, the last entity wins.</summary>
    public static EntityList<T> Create<T>(ReadOnlySpan<T> items) where T : class, IEntity =>
        new(Sequence.DistinctByKey([.. items]));
}

/// <summary>An immutable list that always has at least one item.</summary>
[JsonConverter(typeof(CollectionJsonConverter))]
public sealed class NonEmpty<T> : IReadOnlyList<T>, IEquatable<NonEmpty<T>>
{
    private readonly ImmutableArray<T> _items;

    internal NonEmpty(ImmutableArray<T> items) => _items = items;

    public T First => _items[0];

    public int Count => _items.Length;

    public T this[int index] => _items[index];

    public NonEmpty<T> With(T item) => new(Sequence.DistinctByKey(_items.Add(item)));

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(NonEmpty<T>? other) => other is not null && _items.AsSpan().SequenceEqual(other._items.AsSpan());

    public override bool Equals(object? obj) => Equals(obj as NonEmpty<T>);

    public override int GetHashCode() => Sequence.Hash(_items);

    public override string ToString() => $"[{string.Join(", ", _items)}]";
}

public static class NonEmpty
{
    /// <summary>Returns null when there is nothing in <paramref name="items"/>.</summary>
    public static NonEmpty<T>? From<T>(IEnumerable<T> items)
    {
        var array = Sequence.DistinctByKey(items.ToImmutableArray());
        return array.IsEmpty ? null : new(array);
    }

    public static NonEmpty<T> Of<T>(T first, params ReadOnlySpan<T> rest) => new(Sequence.DistinctByKey([first, .. rest]));
}

internal static class Sequence
{
    public static ImmutableArray<T> DistinctByKey<T>(ImmutableArray<T> items)
    {
        if (items.Length < 2 || !typeof(IEntity).IsAssignableFrom(typeof(T)))
        {
            return items;
        }

        var positions = new Dictionary<Guid, int>();
        var result = ImmutableArray.CreateBuilder<T>(items.Length);
        foreach (var item in items)
        {
            var key = ((IEntity)item!).Key;
            if (positions.TryGetValue(key, out var position))
            {
                result[position] = item;
            }
            else
            {
                positions.Add(key, result.Count);
                result.Add(item);
            }
        }

        return result.ToImmutable();
    }

    public static int Hash<T>(ImmutableArray<T> items)
    {
        var hash = new HashCode();
        foreach (var item in items)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}
