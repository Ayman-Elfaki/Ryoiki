using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Antiforgery;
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

/// <summary>What the body of a request is.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum BodyKind
{
    Json,
    Form,

    /// <summary>Read as a whole, whatever it is.</summary>
    Raw,

    /// <summary>Left to the feature.</summary>
    Stream,

    None,
}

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

    /// <summary>Where all inputs of a reader for headers or cookies come from.</summary>
    private readonly Func<string, StringValues>? _source;

    /// <summary>Whether an input that is there several times is a list.</summary>
    private readonly bool _isList;

    /// <summary>What the object has, and what of it more than once. Read once, because every input looks for its name.</summary>
    private Dictionary<string, (JsonElement Value, bool IsRepeated)>? _properties;

    private IFormCollection? _form;
    private byte[]? _raw;

    internal RequestReader(
        string prefix, JsonElement? json, RouteValueDictionaryView? route, IQueryCollection? query, List<Violation> violations, HttpRequest? request = null) =>
        (_prefix, _json, _route, _query, _violations, _request) = (prefix, json, route, query, violations, request);

    private RequestReader(Func<string, StringValues> source, bool isList, List<Violation> violations)
        : this("", null, null, null, violations) => (_source, _isList) = (source, isList);

    public bool IsValid => _violations.Count == 0;

    internal IReadOnlyList<Violation> Violations => _violations;

    /// <summary>Reads headers instead, by their names.</summary>
    /// <param name="isList">Whether commas separate values. Otherwise they are part of the one value.</param>
    public RequestReader Headers(bool isList) => new(
        name =>
        {
            var sent = _request!.Headers[name];
            _headers[name] = sent.ToString();
            return isList ? _request.Headers.GetCommaSeparatedValues(name) : sent;
        },
        isList,
        _violations);

    /// <summary>Reads cookies instead, by their names.</summary>
    public RequestReader Cookies() => new(
        name => _headers[$"cookie {name}"] = _request!.Cookies[name] ?? "",
        isList: false,
        _violations);

    internal static async Task<RequestReader> Create(HttpContext http, BodyKind body)
    {
        var violations = new List<Violation>();
        var json = body == BodyKind.Json && await HasContent(http) ? await ReadJson(http, violations) : null;
        var reader = new RequestReader("", json, new RouteValueDictionaryView(http.Request.RouteValues), http.Request.Query, violations, http.Request);
        if (body == BodyKind.Form)
        {
            reader._form = await ReadForm(http, violations);
        }
        else if (body == BodyKind.Raw)
        {
            using var content = new MemoryStream();
            await http.Request.Body.CopyToAsync(content, http.RequestAborted);
            reader._raw = content.ToArray();
        }

        return reader;
    }

    private static async Task<JsonElement?> ReadJson(HttpContext http, List<Violation> violations)
    {
        try
        {
            var json = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.BodyReader, cancellationToken: http.RequestAborted);
            if (json is { ValueKind: JsonValueKind.Object })
            {
                return json;
            }

            violations.Add(new Violation("$", "The body must be a JSON object."));
        }
        catch (JsonException)
        {
            violations.Add(new Violation("$", "The body is not valid JSON."));
        }

        return null;
    }

    private static async Task<IFormCollection?> ReadForm(HttpContext http, List<Violation> violations)
    {
        // Set by ASP.NET Core, which only looks at the headers unless the host uses tokens. It would throw as soon as the form is read.
        if (http.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: false })
        {
            violations.Add(new Violation("$", "The form comes from another site, or its antiforgery token is missing or invalid."));
            return null;
        }

        if (!http.Request.HasFormContentType)
        {
            return null;
        }

        try
        {
            return await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException and not BadHttpRequestException)
        {
            violations.Add(new Violation("$", "The form is incomplete, invalid or too large."));
            return null;
        }
    }

    /// <summary>The body as it was sent. Null if there is none.</summary>
    public byte[]? Bytes(bool isRequired)
    {
        if (_raw is { Length: > 0 })
        {
            return _raw;
        }

        if (isRequired)
        {
            _violations.Add(new Violation("$", "The body is required."));
        }

        return null;
    }

    /// <summary>The body in the encoding that the request names, or else UTF-8.</summary>
    public string? Text(bool isRequired)
    {
        if (Bytes(isRequired) is not { } bytes)
        {
            return null;
        }

        try
        {
            var encoding = MediaTypeHeaderValue.TryParse(_request!.ContentType, out var type) && type.Charset.HasValue
                ? Encoding.GetEncoding(type.Charset.Value.Trim('"'), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                : new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            using var reader = new StreamReader(new MemoryStream(bytes), encoding);
            if (reader.ReadToEnd() is var text && !text.Contains('\0'))
            {
                return text;
            }

            _violations.Add(new Violation("$", ValueRules.NullCharacter));
        }
        catch (ArgumentException)
        {
            _violations.Add(new Violation("$", "The body is not text in the encoding that its Content-Type names, or else UTF-8."));
        }

        return null;
    }

    /// <summary>The body while it arrives.</summary>
    public Stream Stream() => _request!.Body;

    /// <summary>One uploaded file.</summary>
    public IFormFile? File(string name, bool isRequired)
    {
        var files = Files(name, isRequired);
        return files is null or [_] || new WireNode(name, null, default, _violations).Fail("Is given more than once.") ? files?[0] : null;
    }

    /// <summary>All files of one field. Null if there are none.</summary>
    public IReadOnlyList<IFormFile>? Files(string name, bool isRequired)
    {
        if (_form?.Files.GetFiles(name) is { Count: > 0 } files)
        {
            return files;
        }

        if (isRequired)
        {
            new WireNode(name, null, default, _violations).Fail("Is required.");
        }

        return null;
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
    internal async Task<string> Fingerprint()
    {
        List<object?> request = [_request!.Path.Value, _request.QueryString.Value, _json?.GetRawText(), _headers];
        if (_raw is not null)
        {
            request.Add(SHA256.HashData(_raw));
        }

        // What separates the parts of a form is another text every time.
        foreach (var field in (_form ?? Enumerable.Empty<KeyValuePair<string, StringValues>>()).OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            request.Add(field.Key);
            request.Add(field.Value.ToArray());
        }

        foreach (var file in _form?.Files ?? Enumerable.Empty<IFormFile>())
        {
            await using var content = file.OpenReadStream();
            request.AddRange([file.Name, file.FileName, file.ContentType, await SHA256.HashDataAsync(content, _request.HttpContext.RequestAborted)]);
        }

        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
    }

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

    /// <summary>What becomes of a property that the request may leave out.</summary>
    public Change<T> Change<T>(string name, WireReader<T> read) where T : notnull =>
        Has(name) && Required(name, read) is var value && value is not null ? new(value) : default;

    public Change<T?> ChangeOrNull<T>(string name, WireReader<T> read) where T : class => Has(name) ? new(Optional(name, read)) : default;

    public Change<T?> ChangeOrNullStruct<T>(string name, WireReader<T> read) where T : struct => Has(name) ? new(OptionalStruct(name, read)) : default;

    private static bool IsRepeated(WireNode node) => node.IsRepeated && !node.Fail("Is given more than once.");

    // The route wins over the body: the URL names the thing being changed.
    private WireNode Find(string name)
    {
        var path = _prefix + name;
        if (_source is not null)
        {
            var sent = _source(name);
            return new WireNode(path, null, HasText(sent) ? sent : default, _violations, isRepeated: !_isList && sent.Count > 1);
        }

        if (_route?.Find(name) is { } text)
        {
            return new WireNode(path, null, text, _violations);
        }

        if (_json is { ValueKind: JsonValueKind.Object } json && (_properties ??= PropertiesOf(json)).TryGetValue(name, out var found))
        {
            return new WireNode(path, found.Value, default, _violations, found.IsRepeated);
        }

        // A form sends every field, also those that nobody has filled in.
        return _form is not null && _form.TryGetValue(name, out var field)
            ? new WireNode(path, null, HasText(field) ? field : default, _violations)
            : new WireNode(path, null, _query?[name] ?? default, _violations);
    }

    /// <summary>By name in any casing. The first one counts, as long as nobody asks for one that is repeated.</summary>
    private static Dictionary<string, (JsonElement Value, bool IsRepeated)> PropertiesOf(JsonElement json)
    {
        var properties = new Dictionary<string, (JsonElement Value, bool IsRepeated)>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in json.EnumerateObject())
        {
            if (NameOf(property) is { } name && !properties.TryAdd(name, (property.Value, false)))
            {
                properties[name] = (properties[name].Value, true);
            }
        }

        return properties;
    }

    private static bool HasText(StringValues text) => text.Any(part => !string.IsNullOrEmpty(part));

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
