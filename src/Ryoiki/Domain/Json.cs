using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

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
