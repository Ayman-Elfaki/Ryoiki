using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ryoiki;

/// <summary>Writes an ID as its GUID. Attached by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class IdJsonConverter<TId> : JsonConverter<TId> where TId : struct, IId<TId>
{
    public override TId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TryGetGuid(out var value) && value != Guid.Empty
            ? TId.From(value)
            : throw new JsonException($"Expected a non-empty {typeof(TId).Name}.");

    public override void Write(Utf8JsonWriter writer, TId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);

    public override TId ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        Guid.TryParse(reader.GetString(), out var value) && value != Guid.Empty
            ? TId.From(value)
            : throw new JsonException($"Expected a non-empty {typeof(TId).Name}.");

    public override void WriteAsPropertyName(Utf8JsonWriter writer, TId value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.Value.ToString());
}

/// <summary>
/// Writes a value object as its primitive. Reading skips validation because it is used for stored events and rows;
/// requests go through <c>Parse</c> instead.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ValueJsonConverter<TValue, TPrimitive> : JsonConverter<TValue>
    where TValue : class, IValue<TValue, TPrimitive>
    where TPrimitive : notnull
{
    public override TValue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        TValue.Rehydrate(JsonSerializer.Deserialize<TPrimitive>(ref reader, options)
            ?? throw new JsonException($"Expected a {typeof(TValue).Name}."));

    public override void Write(Utf8JsonWriter writer, TValue value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Value, options);

    public override TValue ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        TValue.Rehydrate(Primitive(options).ReadAsPropertyName(ref reader, typeof(TPrimitive), options)
            ?? throw new JsonException($"Expected a {typeof(TValue).Name}."));

    public override void WriteAsPropertyName(Utf8JsonWriter writer, TValue value, JsonSerializerOptions options) =>
        Primitive(options).WriteAsPropertyName(writer, value.Value, options);

    private static JsonConverter<TPrimitive> Primitive(JsonSerializerOptions options) =>
        (JsonConverter<TPrimitive>)options.GetConverter(typeof(TPrimitive));
}

/// <summary>Reads and writes <see cref="NonEmpty{T}"/> and <see cref="EntityList{T}"/> as arrays.</summary>
internal sealed class CollectionJsonConverter : JsonConverterFactory
{
    public override bool CanConvert(Type type) => type.IsGenericType
        && (type.GetGenericTypeDefinition() == typeof(NonEmpty<>) || type.GetGenericTypeDefinition() == typeof(EntityList<>));

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(
            (type.GetGenericTypeDefinition() == typeof(NonEmpty<>) ? typeof(NonEmptyConverter<>) : typeof(EntityListConverter<>))
            .MakeGenericType(type.GetGenericArguments()))!;

    private static void WriteItems<T>(Utf8JsonWriter writer, IReadOnlyList<T> items, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in items)
        {
            JsonSerializer.Serialize(writer, item, options);
        }

        writer.WriteEndArray();
    }

    private sealed class NonEmptyConverter<T> : JsonConverter<NonEmpty<T>>
    {
        public override NonEmpty<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            NonEmpty.From(JsonSerializer.Deserialize<ImmutableArray<T>>(ref reader, options))
                ?? throw new JsonException("Expected at least one item.");

        public override void Write(Utf8JsonWriter writer, NonEmpty<T> value, JsonSerializerOptions options) =>
            WriteItems(writer, value, options);
    }

    private sealed class EntityListConverter<T> : JsonConverter<EntityList<T>> where T : class, IEntity
    {
        public override EntityList<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<ImmutableArray<T>>(ref reader, options) is var items && items.Contains(null!)
                ? throw new JsonException($"Expected a {typeof(T).Name}, but there is a null.")
                : EntityList.Create<T>(items.AsSpan());

        public override void Write(Utf8JsonWriter writer, EntityList<T> value, JsonSerializerOptions options) =>
            WriteItems(writer, value, options);
    }
}

/// <summary>
/// Validates value objects inside input that is deserialized as a whole. Their own converter does not, because it reads
/// stored data.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ParsingConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type type) => Contract(type) is not null;

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(
            typeof(ParsingConverter<,>).MakeGenericType(type, Contract(type)!.GetGenericArguments()[1]))!;

    private static Type? Contract(Type type) => type.GetInterfaces().FirstOrDefault(contract =>
        contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IValue<,>));
}

internal sealed class ParsingConverter<TValue, TPrimitive> : JsonConverter<TValue>
    where TValue : class, IValue<TValue, TPrimitive>
    where TPrimitive : notnull
{
    public override TValue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        Parse(JsonSerializer.Deserialize<TPrimitive>(ref reader, options));

    public override TValue ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        Parse(((JsonConverter<TPrimitive>)options.GetConverter(typeof(TPrimitive))).ReadAsPropertyName(ref reader, typeof(TPrimitive), options));

    private static TValue Parse(TPrimitive? primitive) =>
        TValue.Parse(primitive) switch
        {
            TValue value => value,
            Error.Validation invalid => throw new InvalidValueException(
                $"Contains an invalid {typeof(TValue).Name}. {string.Join(" ", invalid.Violations.Select(violation => violation.Message))}"),
            Error error => throw new InvalidValueException(error.Message),
        };

    public override void Write(Utf8JsonWriter writer, TValue value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Value, options);
}

/// <summary>A value breaks its rules. The message is for whoever sent it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class InvalidValueException(string message) : Exception(message);

/// <summary>Reads as the framework does, and then has the last word about it.</summary>
/// <param name="problem">Gets the value and its text, which is empty for a JSON number. Null when it is fine.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CheckedConverter<T>(Func<T, string, string?> problem) : JsonConverter<T> where T : struct
{
    private static readonly JsonSerializerOptions Plain = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var text = reader.TokenType == JsonTokenType.String ? reader.GetString()! : "";
        return Check(JsonSerializer.Deserialize<T>(ref reader, Plain), text);
    }

    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var text = reader.GetString()!;
        return Check(((JsonConverter<T>)Plain.GetConverter(type)).ReadAsPropertyName(ref reader, type, Plain), text);
    }

    private T Check(T value, string text) => problem(value, text) is { } message ? throw new InvalidValueException(message) : value;

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, Plain);
}

/// <summary>Times that a person or a client may write in a way that means something else than they think.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CheckedTimes
{
    public const string NeedsOffset = "Must be a date and time with an offset, such as 2027-01-31T12:00:00Z.";

    public const string NeedsHours = "Must be hours:minutes:seconds, such as 00:30:00, or 1.00:00:00 for a day.";

    /// <summary>Without an offset it would be another moment on every server that is in another time zone.</summary>
    public static JsonConverter<DateTimeOffset> WithOffset { get; } = new CheckedConverter<DateTimeOffset>((_, text) =>
        text.IndexOf('T') is >= 0 and var time && text.AsSpan(time).IndexOfAny('Z', '+', '-') >= 0 ? null : NeedsOffset);

    /// <summary>A number alone would be days.</summary>
    public static JsonConverter<TimeSpan> WithHours { get; } = new CheckedConverter<TimeSpan>((_, text) => text.Contains(':') ? null : NeedsHours);
}
