using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ryoiki;

/// <summary>
/// Which items of a property's collection may be null, at every depth. The serializer checks properties but not what is
/// inside their collections. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CollectionItems
{
    private static readonly ConcurrentDictionary<PropertyInfo, CollectionItems?> Known = new();

    private readonly bool _required;
    private readonly CollectionItems? _nested;

    private CollectionItems(bool required, CollectionItems? nested) => (_required, _nested) = (required, nested);

    /// <summary>The rule for a property, or null when there is nothing to check.</summary>
    public static CollectionItems? Of(PropertyInfo property) => Known.GetOrAdd(property, static property =>
        DependsOnTypeArgument(property) ? null : Of(new NullabilityInfoContext().Create(property)));

    /// <summary>Whether there is a null where the type does not allow one.</summary>
    public bool LacksOne(object? collection)
    {
        foreach (var item in collection is IDictionary dictionary ? dictionary.Values : collection as IEnumerable ?? Array.Empty<object>())
        {
            if (item is null ? _required : _nested?.LacksOne(item) == true)
            {
                return true;
            }
        }

        return false;
    }

    private static CollectionItems? Of(NullabilityInfo collection)
    {
        var type = Nullable.GetUnderlyingType(collection.Type) ?? collection.Type;
        var item = collection.ElementType ?? (typeof(IEnumerable).IsAssignableFrom(type)
            ? collection.GenericTypeArguments switch
            {
                [var single] => single,
                [_, var value] => value,
                _ => null,
            }
            : null);
        if (item is null)
        {
            return null;
        }

        var (required, nested) = (item.ReadState == NullabilityState.NotNull && !item.Type.IsValueType, Of(item));
        return required || nested is not null ? new CollectionItems(required, nested) : null;
    }

    /// <summary>What <c>T</c> stands for cannot tell whether it allows null, so nothing is assumed.</summary>
    private static bool DependsOnTypeArgument(PropertyInfo property) =>
        property.DeclaringType is { IsGenericType: true } type
        && type.GetGenericTypeDefinition().GetProperty(property.Name) is not { PropertyType.ContainsGenericParameters: false };
}

/// <summary>Reads and writes a property like the serializer would, and refuses nulls inside its collection.</summary>
internal sealed class CollectionItemsConverter<T>(CollectionItems items) : JsonConverter<T>
{
    public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        Check(JsonSerializer.Deserialize<T>(ref reader, options));

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, Check(value), options);

    private T? Check(T? value) =>
        items.LacksOne(value) ? throw new JsonException("A collection holds a null that its type does not allow.") : value;
}
