using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ryoiki;

/// <summary>
/// The JSON of events, job arguments and columns. It refuses to restore anything incomplete: a missing or null value is only
/// accepted where the type allows null or has a default. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StoredJson
{
    /// <summary>Requires every constructor parameter that is neither nullable nor optional, and every item of a collection.</summary>
    public static IJsonTypeInfoResolver Complete { get; } = new DefaultJsonTypeInfoResolver { Modifiers = { Require } };

    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>For what a person has changed. Nobody has checked that yet, and a typing error must not go unnoticed.</summary>
    private static readonly JsonSerializerOptions Edited = new(Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new ParsingConverterFactory(), CheckedTimes.WithOffset, CheckedTimes.WithHours },
    };

    /// <summary>Checks data that a person has changed, and returns it as it would have been stored.</summary>
    public static Result<string> Check(string json, Type type)
    {
        try
        {
            return JsonSerializer.Deserialize(json, type, Edited) is { } value
                ? JsonSerializer.Serialize(value, type, Options)
                : new Error.Validation("payload", "Must not be null.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidValueException)
        {
            return new Error.Validation("payload", exception.Message);
        }
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = Complete,
            RespectNullableAnnotations = true,
            Converters = { new EnumNameConverter() },
        };
        options.MakeReadOnly();
        return options;
    }

    private static void Require(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            property.IsRequired |= property.AssociatedParameter is { HasDefaultValue: false, IsNullable: false };
            if (property is { CustomConverter: null, NumberHandling: null, ObjectCreationHandling: null, AttributeProvider: PropertyInfo member }
                && CollectionItems.Of(member) is { } items)
            {
                property.CustomConverter = (JsonConverter)Activator.CreateInstance(
                    typeof(CollectionItemsConverter<>).MakeGenericType(property.PropertyType), items)!;
            }
        }
    }

    /// <summary>
    /// Stores names, so that members can be reordered. Numbers can still be read. An enum with a converter of its own keeps
    /// it, which it would not if the framework's converter were used directly.
    /// </summary>
    private sealed class EnumNameConverter : JsonConverterFactory
    {
        private readonly JsonStringEnumConverter _names = new();

        public override bool CanConvert(Type type) => type.IsEnum && !type.IsDefined(typeof(JsonConverterAttribute), inherit: false);

        public override JsonConverter? CreateConverter(Type type, JsonSerializerOptions options) => _names.CreateConverter(type, options);
    }
}
