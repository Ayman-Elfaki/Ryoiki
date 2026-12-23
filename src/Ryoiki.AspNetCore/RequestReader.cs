using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Ryoiki.AspNetCore;

/// <summary>One raw input: a JSON element from the body, or text from the route or query string.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct WireNode
{
    private readonly List<Violation> _violations;

    internal WireNode(string path, JsonElement? json, StringValues text, List<Violation> violations)
    {
        (Path, Json, Text) = (path, json, text);
        _violations = violations;
    }

    public string Path { get; }

    internal JsonElement? Json { get; }

    internal StringValues Text { get; }

    internal bool IsMissing => Json is { } json
        ? json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        : Text.Count == 0;

    internal bool Fail(string message)
    {
        _violations.Add(new Violation(Path, message));
        return false;
    }

    internal WireNode Item(int index, JsonElement? json, StringValues text) => new($"{Path}[{index}]", json, text, _violations);

    internal RequestReader AsObject() => new(Path + ".", Json, null, null, _violations);

    /// <summary>Reports the problems a value object found, at this input's path.</summary>
    internal bool Fail(Error error)
    {
        if (error is Error.Validation validation)
        {
            foreach (var violation in validation.Violations)
            {
                _violations.Add(violation with { Path = Path + violation.Path });
            }

            return false;
        }

        return Fail(error.Message);
    }
}

/// <summary>Reads one input as a <typeparamref name="T"/>, or records why it cannot.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate bool WireReader<T>(WireNode node, [MaybeNullWhen(false)] out T value);

/// <summary>
/// Reads a message from a request. It never stops at the first problem: every invalid input ends up in the response.
/// Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RequestReader
{
    private readonly string _prefix;
    private readonly JsonElement? _json;
    private readonly RouteValueDictionaryView? _route;
    private readonly IQueryCollection? _query;
    private readonly List<Violation> _violations;

    internal RequestReader(
        string prefix, JsonElement? json, RouteValueDictionaryView? route, IQueryCollection? query, List<Violation> violations) =>
        (_prefix, _json, _route, _query, _violations) = (prefix, json, route, query, violations);

    public bool IsValid => _violations.Count == 0;

    internal IReadOnlyList<Violation> Violations => _violations;

    internal static async Task<RequestReader> Create(HttpContext http, bool hasBody)
    {
        var violations = new List<Violation>();
        JsonElement? json = null;
        if (hasBody && await HasContent(http))
        {
            try
            {
                json = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.BodyReader, cancellationToken: http.RequestAborted);
                if (json is not { ValueKind: JsonValueKind.Object })
                {
                    json = null;
                    violations.Add(new Violation("$", "The body must be a JSON object."));
                }
            }
            catch (JsonException)
            {
                violations.Add(new Violation("$", "The body is not valid JSON."));
            }
        }

        return new RequestReader("", json, new RouteValueDictionaryView(http.Request.RouteValues), http.Request.Query, violations);
    }

    public T Required<T>(string name, WireReader<T> read)
    {
        var node = Find(name);
        if (node.IsMissing)
        {
            node.Fail("Is required.");
            return default!;
        }

        return read(node, out var value) ? value : default!;
    }

    public T? Optional<T>(string name, WireReader<T> read) where T : class =>
        Find(name) is { IsMissing: false } node && read(node, out var value) ? value : null;

    public T? OptionalStruct<T>(string name, WireReader<T> read) where T : struct =>
        Find(name) is { IsMissing: false } node && read(node, out var value) ? value : null;

    // The route wins over the body: the URL names the thing being changed.
    private WireNode Find(string name)
    {
        var path = _prefix + name;
        if (_route?.Find(name) is { } text)
        {
            return new WireNode(path, null, text, _violations);
        }

        if (_json is { ValueKind: JsonValueKind.Object } json)
        {
            foreach (var property in json.EnumerateObject())
            {
                if (string.Equals(NameOf(property), name, StringComparison.OrdinalIgnoreCase))
                {
                    return new WireNode(path, property.Value, default, _violations);
                }
            }
        }

        return new WireNode(path, null, _query?[name] ?? default, _violations);
    }

    /// <summary>JSON can escape half a character. No property of a message has such a name.</summary>
    private static string? NameOf(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Looks at the body itself, because a request without one need not say so in its headers.</summary>
    private static async Task<bool> HasContent(HttpContext http)
    {
        var start = await http.Request.BodyReader.ReadAsync(http.RequestAborted);
        http.Request.BodyReader.AdvanceTo(start.Buffer.Start);
        return !start.Buffer.IsEmpty;
    }

    internal sealed class RouteValueDictionaryView(Microsoft.AspNetCore.Routing.RouteValueDictionary values)
    {
        public string? Find(string name) => values.TryGetValue(name, out var value) ? value?.ToString() : null;
    }
}

/// <summary>The readers that generated code composes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WireReaders
{
    /// <summary>For what generated code does not take apart. As strict about missing values as the generated code is.</summary>
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = StoredJson.Complete,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false), new ParsingConverterFactory(), new TextConverter() },
    };

    public static bool Id<TId>(WireNode node, out TId value) where TId : struct, IId<TId>
    {
        value = default;
        if (!Scalar<Guid>(node, out var guid))
        {
            return false;
        }

        if (guid == Guid.Empty)
        {
            return node.Fail("Must not be empty.");
        }

        value = TId.From(guid);
        return true;
    }

    public static bool Value<TValue, TPrimitive>(WireNode node, [MaybeNullWhen(false)] out TValue value)
        where TValue : class, IValue<TValue, TPrimitive>
        where TPrimitive : notnull
    {
        value = null;
        if (!Scalar<TPrimitive>(node, out var primitive))
        {
            return false;
        }

        var parsed = TValue.Parse(primitive);
        return parsed.TryGetValue(out Error? error) ? node.Fail(error) : parsed.TryGetValue(out value);
    }

    public static bool Scalar<T>(WireNode node, [MaybeNullWhen(false)] out T value)
    {
        var succeeded = node.Json is not null ? Json(node, out value)
            : node.Text is [{ } text] && TextParser<T>.TryParse(text, out value) ? true
            : Fail(node, out value);
        return succeeded && value is string read && read.Contains('\0') ? node.Fail(ValueRules.NullCharacter) : succeeded;
    }

    public static bool Json<T>(WireNode node, [MaybeNullWhen(false)] out T value)
    {
        try
        {
            value = node.Json is { } json ? json.Deserialize<T>(Options) : default;
            return value is not null || Fail(node, out value);
        }
        catch (InvalidValueException exception)
        {
            value = default;
            return node.Fail(exception.Message);
        }
        catch (JsonException)
        {
            return Fail(node, out value);
        }
    }

    /// <summary>Reads the value of a property as a whole. The property tells which items of a collection may be null.</summary>
    public static WireReader<T> Json<TOwner, T>(string property)
    {
        var items = typeof(TOwner).GetProperty(property) is { } member ? CollectionItems.Of(member) : null;
        return (WireNode node, [MaybeNullWhen(false)] out T value) =>
            Json(node, out value) && (items?.LacksOne(value) != true || node.Fail("Must not contain null."));
    }

    public static WireReader<IReadOnlyList<T>> List<T>(WireReader<T> read) =>
        (WireNode node, [MaybeNullWhen(false)] out IReadOnlyList<T> value) =>
        {
            if (node.Json is { ValueKind: not JsonValueKind.Array })
            {
                value = null;
                return node.Fail("Must be a list.");
            }

            var nodes = node.Json is { } json
                ? json.EnumerateArray().Select((item, index) => node.Item(index, item, default))
                : node.Text.Select((item, index) => node.Item(index, null, item));
            var items = new List<T>();
            var succeeded = true;
            foreach (var item in nodes)
            {
                if (item.IsMissing)
                {
                    succeeded = item.Fail("Is required.");
                }
                else if (read(item, out var parsed))
                {
                    items.Add(parsed);
                }
                else
                {
                    succeeded = false;
                }
            }

            value = items;
            return succeeded;
        };

    /// <summary>A list of any other type, such as an array.</summary>
    public static WireReader<TList> Collection<T, TList>(WireReader<T> read, Func<IReadOnlyList<T>, TList> create) where TList : notnull
    {
        var list = List(read);
        return (WireNode node, [MaybeNullWhen(false)] out TList value) =>
        {
            var succeeded = list(node, out var items);
            value = succeeded ? create(items!) : default;
            return succeeded;
        };
    }

    public static WireReader<NonEmpty<T>> NonEmpty<T>(WireReader<T> read)
    {
        var list = List(read);
        return (WireNode node, [MaybeNullWhen(false)] out NonEmpty<T> value) =>
        {
            value = null;
            if (!list(node, out var items))
            {
                return false;
            }

            value = Ryoiki.NonEmpty.From(items);
            return value is not null || node.Fail("Must not be empty.");
        };
    }

    public static WireReader<T> Object<T>(Func<RequestReader, T?> read) where T : class =>
        (WireNode node, [MaybeNullWhen(false)] out T value) =>
        {
            value = null;
            if (node.Json is not { ValueKind: JsonValueKind.Object })
            {
                return node.Fail("Must be an object.");
            }

            value = read(node.AsObject());
            return value is not null;
        };

    private static bool Fail<T>(WireNode node, [MaybeNullWhen(false)] out T value)
    {
        value = default;
        return node.Fail(typeof(T).IsEnum
            ? $"Must be one of {string.Join(", ", Enum.GetNames(typeof(T)))}."
            : $"Must be a {FriendlyName(typeof(T))}.");
    }

    private static string FriendlyName(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.String => "text",
        TypeCode.Boolean => "boolean",
        TypeCode.Decimal or TypeCode.Double or TypeCode.Single => "number",
        >= TypeCode.SByte and <= TypeCode.UInt64 => "whole number",
        _ => type.Name,
    };

    /// <summary>Parses route and query text with the type's own invariant <c>TryParse</c>.</summary>
    private static class TextParser<T>
    {
        private delegate bool Parse(string text, [MaybeNullWhen(false)] out T value);

        private static readonly Parse Instance = Create();

        public static bool TryParse(string text, [MaybeNullWhen(false)] out T value) => Instance(text, out value);

        private static Parse Create()
        {
            var method = typeof(T).IsEnum ? nameof(EnumText)
                : typeof(T).GetInterfaces().Any(contract =>
                    contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IParsable<>)) ? nameof(ParsableText)
                : throw new NotSupportedException($"{typeof(T)} cannot be read from text.");
            return typeof(TextParser<T>)
                .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(typeof(T)).CreateDelegate<Parse>();
        }

        private static bool EnumText<TEnum>(string text, out TEnum value) where TEnum : struct, Enum =>
            Enum.TryParse(text, ignoreCase: true, out value) && Enum.GetNames<TEnum>().Contains(text, StringComparer.OrdinalIgnoreCase);

        private static bool ParsableText<TParsable>(string text, [MaybeNullWhen(false)] out TParsable value)
            where TParsable : IParsable<TParsable> =>
            TParsable.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>
/// Validates value objects inside input that is deserialized as a whole. Their own converter does not, because it reads
/// stored data.
/// </summary>
internal sealed class ParsingConverterFactory : JsonConverterFactory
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

/// <summary>Refuses what a database could not store, wherever it is in the input.</summary>
internal sealed class TextConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Check(reader.GetString());

    public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Check(reader.GetString())!;

    private static string? Check(string? text) =>
        text?.Contains('\0') == true ? throw new InvalidValueException(ValueRules.NullCharacter) : text;

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);

    public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WritePropertyName(value);
}

internal sealed class InvalidValueException(string message) : Exception(message);
