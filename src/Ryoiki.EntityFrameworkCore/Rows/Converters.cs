using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ryoiki.EntityFrameworkCore;

// Expression trees cannot call static abstract members, hence the small static helpers.

public sealed class IdConverter<TId>() : ValueConverter<TId, Guid>(id => id.Value, value => Restore(value))
    where TId : struct, IId<TId>
{
    private static TId Restore(Guid value) => TId.From(value);
}

public sealed class ValueObjectConverter<TValue, TPrimitive>()
    : ValueConverter<TValue, TPrimitive>(value => Store(value.Value), value => Restore(value))
    where TValue : class, IValue<TValue, TPrimitive>
    where TPrimitive : notnull
{
    /// <summary>Instants in UTC, for the same reason as in <see cref="UtcConverter"/>, which only sees plain properties.</summary>
    private static TPrimitive Store(TPrimitive value) =>
        value is DateTimeOffset instant ? (TPrimitive)(object)instant.ToUniversalTime() : value;

    private static TValue Restore(TPrimitive value) => TValue.Rehydrate(value);
}

/// <summary>Stores immutable values without an identity as one JSON column.</summary>
public sealed class JsonColumnConverter<T>() : ValueConverter<T, string>(value => Write(value), json => Read(json))
{
    internal static string Write(T value) => JsonSerializer.Serialize(value, StoredJson.Options);

    private static T Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, StoredJson.Options) ?? throw new CorruptStateException(typeof(T).Name, "the JSON is null.");
        }
        catch (JsonException exception)
        {
            throw new CorruptStateException(typeof(T).Name, exception.Message);
        }
    }
}

public sealed class JsonColumnComparer<T>() : ValueComparer<T>(
    (left, right) => Same(left, right), value => Hash(value), value => value)
{
    /// <summary>Two of these are equal if they share their array, which says nothing about what is in it.</summary>
    private static readonly bool IsArray = typeof(T) is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>);

    /// <summary>Most values are the very same as when they were loaded, and need not be written to see that.</summary>
    private static bool Same(T? left, T? right) =>
        IsMissing(left) || IsMissing(right)
            ? IsMissing(left) && IsMissing(right)
            : IsSame(left!, right!) || JsonColumnConverter<T>.Write(left!) == JsonColumnConverter<T>.Write(right!);

    private static bool IsSame(T left, T right) =>
        IsArray ? EqualityComparer<T>.Default.Equals(left, right) : !typeof(T).IsValueType && ReferenceEquals(left, right);

    /// <summary>A new row starts with an array that is not even empty, and that nobody can write.</summary>
    private static bool IsMissing(T? value) => value is null || (IsArray && EqualityComparer<T>.Default.Equals(value, default));

    private static int Hash(T value) => IsMissing(value) ? 0 : JsonColumnConverter<T>.Write(value).GetHashCode(StringComparison.Ordinal);
}

/// <summary>
/// The same for a <see cref="DateTime"/>. One that does not say what it is counts as UTC, and what is read says that it is.
/// </summary>
public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(value => Utc(value), value => Utc(value))
{
    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
}

/// <summary>Stores instants in UTC, which some databases insist on.</summary>
public sealed class UtcConverter() : ValueConverter<DateTimeOffset, DateTimeOffset>(
    value => value.ToUniversalTime(), value => value);
