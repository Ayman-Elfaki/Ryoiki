using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ryoiki;

/// <summary>Stores the properties with <see cref="SecretAttribute"/> apart from the others. Used by the queues.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Secrets
{
    /// <summary>What is left of a secret. Not an empty text, because some databases store that as null.</summary>
    public const string Removed = "removed";

    private static readonly ConcurrentDictionary<Type, string[]> Known = new();

    /// <summary>What the secrets of a type are called in JSON.</summary>
    public static IReadOnlyList<string> Of(Type type) => Known.GetOrAdd(type, static type => [.. StoredJson.Options.GetTypeInfo(type).Properties
        .Where(property => Has(property.AttributeProvider) || Has(property.AssociatedParameter?.AttributeProvider)).Select(property => property.Name)]);

    /// <summary>Writes an event or arguments.</summary>
    /// <returns>Everything but the secrets, and those, or null if the type has none.</returns>
    public static (string Data, string? Secret) Write(object value) =>
        Split(JsonSerializer.Serialize(value, value.GetType(), StoredJson.Options), value.GetType());

    public static (string Data, string? Secret) Split(string json, Type type)
    {
        if (Of(type) is not { Count: > 0 } names)
        {
            return (json, null);
        }

        var data = JsonNode.Parse(json)!.AsObject();
        var secret = new JsonObject();
        foreach (var name in names)
        {
            if (data.Remove(name, out var value))
            {
                secret.Add(name, value);
            }
        }

        return (data.ToJsonString(StoredJson.Options), secret.ToJsonString(StoredJson.Options));
    }

    /// <summary>Puts together what <see cref="Split"/> has taken apart. The row decides that and not the type, which may have changed since.</summary>
    public static string Join(string data, string? secret)
    {
        if (secret is null)
        {
            return data;
        }

        if (secret == Removed)
        {
            throw new InvalidOperationException("Its [Secret] is removed.");
        }

        var all = JsonNode.Parse(data)!.AsObject();
        foreach (var (name, value) in JsonNode.Parse(secret)!.AsObject().ToList())
        {
            all[name] = value?.DeepClone();
        }

        return all.ToJsonString(StoredJson.Options);
    }

    private static bool Has(ICustomAttributeProvider? provider) => provider?.IsDefined(typeof(SecretAttribute), inherit: false) == true;
}
