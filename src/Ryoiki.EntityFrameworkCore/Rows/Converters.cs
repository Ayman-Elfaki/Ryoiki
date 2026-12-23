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
    private static bool Same(T? left, T? right) =>
        left is null || right is null
            ? left is null && right is null
            : JsonColumnConverter<T>.Write(left) == JsonColumnConverter<T>.Write(right);

    private static int Hash(T value) => JsonColumnConverter<T>.Write(value).GetHashCode(StringComparison.Ordinal);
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
