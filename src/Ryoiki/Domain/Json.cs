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
}
