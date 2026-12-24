using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Ryoiki.AspNetCore;

/// <summary>One raw input: a JSON element from the body, or text from the route or query string.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct WireNode
{
    private readonly List<Violation> _violations;

    internal WireNode(string path, JsonElement? json, StringValues text, List<Violation> violations, bool isRepeated = false)
    {
        (Path, Json, Text, IsRepeated) = (path, json, text, isRepeated);
        _violations = violations;
    }

    public string Path { get; }

    internal JsonElement? Json { get; }

    internal StringValues Text { get; }

    /// <summary>
    /// Whether the same object has it more than once. JSON does not say which one counts, and something that checked the
    /// request on its way here may have gone by the other.
    /// </summary>
    internal bool IsRepeated { get; }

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
    internal const string CheckName = "validateOnly";
    internal const string KeyHeader = "Idempotency-Key";

    private readonly string _prefix;
    private readonly JsonElement? _json;
    private readonly RouteValueDictionaryView? _route;
    private readonly IQueryCollection? _query;
    private readonly List<Violation> _violations;

    /// <summary>Null for an object inside of the body.</summary>
    private readonly HttpRequest? _request;

    /// <summary>What was read from elsewhere than the URL and the body.</summary>
    private readonly SortedDictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    internal RequestReader(
        string prefix, JsonElement? json, RouteValueDictionaryView? route, IQueryCollection? query, List<Violation> violations, HttpRequest? request = null) =>
        (_prefix, _json, _route, _query, _violations, _request) = (prefix, json, route, query, violations, request);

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

        return new RequestReader("", json, new RouteValueDictionaryView(http.Request.RouteValues), http.Request.Query, violations, http.Request);
    }

    /// <summary>Whether the request only asks what would become of it. One that asks in a way that is not understood must not run.</summary>
    internal bool IsCheck()
    {
        var asked = _query?[CheckName] ?? default;
        return asked.Count > 0 && ((asked is [{ } text] && bool.TryParse(text, out var isCheck))
            ? isCheck
            : new WireNode(CheckName, null, asked, _violations).Fail("Must be true or false."));
    }

    /// <summary>Null if there is none, which is an error.</summary>
    internal string? IdempotencyKey()
    {
        var sent = _request!.Headers[KeyHeader];
        if (sent is [{ Length: > 0 } key] && !string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        new WireNode(KeyHeader, null, sent, _violations).Fail(sent.Count > 1 ? "Is given more than once." : "Is required. Choose one for each request, and send the same one if you repeat it.");
        return null;
    }

    /// <summary>The same for the same request. Called after everything has been read.</summary>
    internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object?[]
    {
        _request!.Path.Value, _request.QueryString.Value, _json?.GetRawText(), _headers,
    })));

    /// <summary>The version in the <c>If-Match</c> header.</summary>
    /// <param name="allowsAny">Whether the message can also say that any version will do.</param>
    public long? IfMatch(bool isRequired, bool allowsAny)
    {
        var node = new WireNode(HeaderNames.IfMatch, null, _request?.Headers.IfMatch ?? default, _violations);
        _headers[node.Path] = node.Text.ToString();
        if (isRequired && node.IsMissing)
        {
            node.Fail("Is required. Send the ETag of what you have seen.");
        }

        return EntityTags.Read(_request, allowsAny, node.Fail);
    }

    /// <summary>Whether the request says anything about it, even if that is null. Otherwise its default counts.</summary>
    public bool Has(string name) => Find(name) is var node && (node.Json is not null || node.Text.Count > 0);

    public T Required<T>(string name, WireReader<T> read)
    {
        var node = Find(name);
        if (IsRepeated(node))
        {
            return default!;
        }

        if (node.IsMissing)
        {
            node.Fail("Is required.");
            return default!;
        }

        return read(node, out var value) ? value : default!;
    }

    public T? Optional<T>(string name, WireReader<T> read) where T : class =>
        Find(name) is var node && !IsRepeated(node) && !node.IsMissing && read(node, out var value) ? value : null;

    public T? OptionalStruct<T>(string name, WireReader<T> read) where T : struct =>
        Find(name) is var node && !IsRepeated(node) && !node.IsMissing && read(node, out var value) ? value : null;

    private static bool IsRepeated(WireNode node) => node.IsRepeated && !node.Fail("Is given more than once.");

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
            JsonElement? found = null;
            var isRepeated = false;
            foreach (var property in json.EnumerateObject())
            {
                if (string.Equals(NameOf(property), name, StringComparison.OrdinalIgnoreCase))
                {
                    isRepeated = found is not null;
                    found ??= property.Value;
                    if (isRepeated)
                    {
                        break;
                    }
                }
            }

            if (found is not null)
            {
                return new WireNode(path, found, default, _violations, isRepeated);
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
    internal static async Task<bool> HasContent(HttpContext http)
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
    private const string NotFinite = "Must be a finite number.";

    /// <summary>For what generated code does not take apart. As strict about missing values as the generated code is.</summary>
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = StoredJson.Complete,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        Converters =
        {
            new EnumConverterFactory(),
            new CheckedConverter<double>((value, _) => double.IsFinite(value) ? null : NotFinite),
            new CheckedConverter<float>((value, _) => float.IsFinite(value) ? null : NotFinite),
            new CheckedConverter<Half>((value, _) => Half.IsFinite(value) ? null : NotFinite),
            CheckedTimes.WithOffset,
            CheckedTimes.WithHours,
            new ParsingConverterFactory(),
            new TextConverter(),
        },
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
            : node.Text is [{ } text] ? Text(node, text, out value)
            : Fail(node, out value);
        return succeeded && value is string read && read.Contains('\0') ? node.Fail(ValueRules.NullCharacter) : succeeded;
    }

    public static bool Json<T>(WireNode node, [MaybeNullWhen(false)] out T value) =>
        node.Json is { } json ? Json(node, json, out value) : Fail(node, out value);

    private static bool Json<T>(WireNode node, JsonElement json, [MaybeNullWhen(false)] out T value)
    {
        try
        {
            value = json.Deserialize<T>(Options);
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
            ? OneOf(typeof(T))
            : typeof(T) == typeof(DateTimeOffset) ? CheckedTimes.NeedsOffset
            : typeof(T) == typeof(TimeSpan) ? CheckedTimes.NeedsHours
            : $"Must be a {FriendlyName(typeof(T))}.");
    }

    internal static string OneOf(Type type) => $"Must be one of {string.Join(", ", Enum.GetNames(type))}.";

    private static string FriendlyName(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.String => "text",
        TypeCode.Boolean => "boolean",
        TypeCode.Decimal or TypeCode.Double or TypeCode.Single => "number",
        >= TypeCode.SByte and <= TypeCode.UInt64 => "whole number",
        _ => type.Name,
    };

    /// <summary>
    /// Reads route and query text. Numbers, dates and times are read like in a body, where there is only one way to write
    /// each: their own <c>TryParse</c> takes 1,5 for 15, and 12:00 for noon today.
    /// </summary>
    private static bool Text<T>(WireNode node, string text, [MaybeNullWhen(false)] out T value) =>
        TextParser<T>.Instance is not { } parse ? Json(node, JsonSerializer.SerializeToElement(text), out value)
        : parse(text, out value) || Fail(node, out value);

    /// <summary>The parsers of what is written differently, or more freely, in a URL. Null for everything else.</summary>
    private static class TextParser<T>
    {
        internal delegate bool Parse(string text, [MaybeNullWhen(false)] out T value);

        public static readonly Parse? Instance =
            typeof(T).IsEnum ? Create(nameof(EnumText))
            : typeof(T) == typeof(string) || typeof(T) == typeof(char) || typeof(T) == typeof(bool) || typeof(T) == typeof(Guid) ? Create(nameof(ParsableText))
            : null;

        private static Parse Create(string method) => typeof(TextParser<T>)
            .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(typeof(T)).CreateDelegate<Parse>();

        private static bool EnumText<TEnum>(string text, out TEnum value) where TEnum : struct, Enum =>
            Enum.TryParse(text, ignoreCase: true, out value) && Enum.GetNames<TEnum>().Contains(text, StringComparer.OrdinalIgnoreCase);

        private static bool ParsableText<TParsable>(string text, [MaybeNullWhen(false)] out TParsable value)
            where TParsable : IParsable<TParsable> =>
            TParsable.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>Enums by name. Several names at once are for [Flags]: of any other enum they would make a value it does not have.</summary>
internal sealed class EnumConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type type) => type.IsEnum;

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)typeof(EnumConverterFactory).GetMethod(nameof(Create), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(type).Invoke(null, null)!;

    private static CheckedConverter<TEnum> Create<TEnum>() where TEnum : struct, Enum
    {
        var isFlags = typeof(TEnum).IsDefined(typeof(FlagsAttribute), inherit: false);
        return new((_, text) => isFlags || !text.Contains(',') ? null : WireReaders.OneOf(typeof(TEnum)));
    }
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
