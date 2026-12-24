using System.Buffers.Text;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ryoiki;

/// <summary>A part of a list, and where to go on from there.</summary>
/// <param name="Next">Leads to what comes after it, or null at the end of the list.</param>
/// <param name="Previous">Leads to what comes before it, or null at the start of the list.</param>
/// <param name="Total">How long the whole list is, if that was asked for.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, Cursor? Next, Cursor? Previous, int? Total = null);

/// <summary>
/// A place in a sorted list. Clients send back the one they got and do not look inside. It holds the sorted values of the item
/// there, so do not sort by anything that a caller must not know.
/// </summary>
[Value<string>]
[JsonConverter(typeof(ValueJsonConverter<Cursor, string>))]
public sealed record Cursor : IValue<Cursor, string>
{
    private readonly Place? _place;

    private Cursor(string value, Place? place) => (Value, _place) = (value, place);

    public string Value { get; }

    public static Result<Cursor> Parse(string? value) => Read(value) is { } place
        ? new Cursor(value!, place)
        : new Error.Validation("", "Is not a cursor. Use one that came with a page.");

    static Cursor IValue<Cursor, string>.Rehydrate(string value) => new(value, Read(value));

    /// <summary>Used by <c>ToPage</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Cursor At(string list, IReadOnlyList<JsonElement> keys, bool isBackward)
    {
        var place = new Place(list, keys, isBackward);
        return new Cursor(Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(place)), place);
    }

    /// <summary>The place in this list, or null if the cursor belongs to another one.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public (IReadOnlyList<JsonElement> Keys, bool IsBackward)? In(string list) =>
        _place is { } place && place.List == list ? (place.Keys, place.IsBackward) : null;

    public bool Equals(Cursor? other) => other?.Value == Value;

    public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Value;

    private static Place? Read(string? value)
    {
        if (string.IsNullOrEmpty(value) || !Base64Url.IsValid(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Place>(Base64Url.DecodeFromChars(value)) is { List: not null, Keys: not null } place ? place : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <param name="List">Tells lists and their orders apart.</param>
    private sealed record Place(
        [property: JsonPropertyName("l")] string List,
        [property: JsonPropertyName("k")] IReadOnlyList<JsonElement> Keys,
        [property: JsonPropertyName("b")] bool IsBackward);
}
