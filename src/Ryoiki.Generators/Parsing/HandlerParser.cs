using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>
/// Reads features, event handlers and jobs, which differ only in where their message comes from. The generator ignores
/// invalid ones; the analyzer runs the same parser with a <c>report</c> callback to explain them.
/// </summary>
internal sealed class HandlerParser(INamedTypeSymbol type, Compilation compilation, Action<ISymbol, string>? report)
{
    private static readonly Regex Placeholder = new(@"\{(\*{0,2})(\w+)((?:[^{}]|\{\{|\}\})*)\}");

    private readonly List<ArgumentModel> _arguments = [];
    private ITypeSymbol? _message;

    /// <summary>The list of messages that a batch takes instead of one.</summary>
    private ITypeSymbol? _batch;

    /// <summary>The message properties that a <c>[Load]</c> compares with <c>If-Match</c>.</summary>
    private readonly List<string> _ifMatch = [];

    /// <summary>What a valid feature, event handler or job shows its behaviors.</summary>
    public Wrapped? Wrapped { get; private set; }

    public HandlerModel? Feature(AttributeData attribute)
    {
        _message = Message(type);
        if (Handle() is not { } model)
        {
            return null;
        }

        var verb = attribute.ConstructorArguments is [{ Value: int value }, _] ? Verb(value) : null;
        var route = attribute.ConstructorArguments is [_, { Value: string text }] ? text : null;
        if (attribute.ConstructorArguments.Length == 2 && (verb is null || route is null))
        {
            return Fail(type, "needs a known verb and a route");
        }

        // Reads never commit, so whatever they decide or queue would be lost.
        var reads = Reads(type, attribute);
        var kind = verb switch { "GET" => "Verb.Get feature", "QUERY" => "Verb.Query feature", _ => "feature with a Query" };
        if (reads && model.Outcome is Outcome.Decision or Outcome.Decisions)
        {
            return Fail(type, $"is a {kind} but returns a Decision; reads never write");
        }

        if (reads && _arguments.Any(argument => argument.Kind == ArgumentKind.JobScheduler))
        {
            return Fail(type, $"is a {kind} but takes an IJobScheduler; reads never commit, so the job would never run");
        }

        var retries = attribute.Named<int>("RetryOnConflict");
        if (attribute.NamedArguments.Any(argument => argument.Key == "RetryOnConflict") && (reads ? $"is a {kind}, which never commits, so there is no conflict to retry after"
            : retries < 1 ? "sets RetryOnConflict to a number that never retries. Use at least 1, or leave it out"
            : model.Outcome == Outcome.Decisions ? "returns a list of decisions, some of which would already be saved when it starts over. Return AllOrNothing() of the list"
            : null) is { } pointless)
        {
            return Fail(type, pointless);
        }

        var keep = TimeSpan.Zero;
        var length = attribute.Named<string>("KeepFor");
        if (attribute.Named<bool>("Idempotent"))
        {
            keep = TimeSpan.FromDays(1);
            if ((route is null ? "is Idempotent but has no route, so no request could bring a key. Who calls it from code knows whether it did so before"
                : reads ? $"is a {kind}, which changes nothing. So it can be repeated without being Idempotent"
                : type.Has("PublicAttribute") ? "is Idempotent but also [Public]. A key belongs to a caller, or strangers could see each other's responses. Require a policy"
                : model.Outcome == Outcome.Decisions ? "is Idempotent but returns a list of decisions, which commit one by one. Return AllOrNothing() of the list, so that all of it is done or nothing"
                : length is not null && !Duration.TryParse(length, out keep) ? $"has an invalid KeepFor '{length}'. {Duration.Format}"
                : null) is { } unrepeatable)
            {
                return Fail(type, unrepeatable);
            }
        }
        else if (length is not null)
        {
            return Fail(type, "sets KeepFor, but nothing is kept. Set Idempotent as well");
        }

        var canCheck = attribute.Named<bool>("ValidateOnly");
        if (canCheck && (route is null ? "sets ValidateOnly, but no route that a request could ask to be checked. Call its Handler"
            : reads ? $"is a {kind}, which changes nothing. So nobody needs to ask for ValidateOnly"
            : _message?.PublicProperties().Any(property => string.Equals(property.Name, "ValidateOnly", StringComparison.OrdinalIgnoreCase)) == true
                ? "sets ValidateOnly, but its message has a property of the same name, which a request could not tell apart"
            : null) is { } uncheckable)
        {
            return Fail(type, uncheckable);
        }

        var wire = new List<WireModel>();
        string? body = null;
        if (_message is INamedTypeSymbol message)
        {
            if (message.PrimaryParameters().IsEmpty && message.PublicProperties().Any())
            {
                return Fail(message, "must have a positional message, such as record Command(OrderId Id)");
            }

            if (route is not null && WireParser.Ignored(message) is { } ignored)
            {
                return Fail(message, $"would ignore {ignored.Name} in a request, because it is not a parameter of {message.Name}. Make it one");
            }

            if (!IfMatch(message, route, reads, kind, out var ifMatch))
            {
                return null;
            }

            wire.AddRange(message.PrimaryParameters().Select(WireParser.Input).Select(property => property.Name == ifMatch
                ? property with { Source = WireSource.IfMatch, Default = null, AllowsAny = property.Nullable && !_arguments.Any(argument => argument.Load is { IsPrecondition: true, IsOptional: true }) }
                : property));
            if (!Sources(message, route, verb, wire, attribute.Named<bool>("Form"), keep > TimeSpan.Zero, retries > 0, out body))
            {
                return null;
            }

            if (route is not null && (wire.Select(Unreadable).FirstOrDefault(found => found is not null) ?? Twins(wire)) is { } unreadable)
            {
                return Fail(message, $"cannot be read from a request: {unreadable}");
            }

            if (route is not null && wire.FirstOrDefault(property => IsNested(property) && (verb is "GET" or "DELETE" || body is not null
                || property.Source is WireSource.Header or WireSource.Cookie || (property.Kind == WireKind.Change && IsInRoute(route, property.Name)))) is { } nested)
            {
                return Fail(message, $"cannot read {nested.Name} from {nested.Source switch
                {
                    WireSource.Header => "a header",
                    WireSource.Cookie => "a cookie",
                    _ => body == "Form" ? "a form, which only has texts and files" : "a route or query string",
                }}");
            }

            if (verb is "POST" or "PUT" or "PATCH" or "QUERY" && wire.Select(Unwritable).FirstOrDefault(found => found is not null) is { } unwritable)
            {
                return Fail(message, $"has a default for {unwritable.Name} that JSON cannot write, so OpenAPI could not describe the message. Make it nullable with a default of null, and decide in Handle");
            }
        }

        if (route is not null && RouteProblem(route, wire) is { } problem)
        {
            return Fail(type, problem);
        }

        if (!Group(attribute, route, out var group) || Policies() is not { } policies || Behaviors(type, report) is not { } behaviors)
        {
            return null;
        }

        var respond = type.GetMembers("Respond").OfType<IMethodSymbol>().FirstOrDefault(method =>
            method.IsStatic && method.Parameters.Length == model.Decided.Count);
        if (model.Outcome == Outcome.Decision && respond is null
            && (type.GetTypeMembers("Response").Any() || type.GetMembers("Respond").Any()))
        {
            return Fail(type, model.Decided.Count == 1
                ? "needs a static Respond method that creates its response from the new state"
                : $"needs a static Respond method that creates its response from the {model.Decided.Count} new states, in the order they are returned");
        }

        if (respond is not null && (respond.ReturnsVoid || respond.ReturnType.UnwrapTask().Async
            || respond.ReturnType.IsRyoiki("Result") || respond.ReturnType.IsRyoiki("Result`1") || CommitsAtOnce(respond.ReturnType)))
        {
            return Fail(respond, "must return the response itself from Respond. The decision is already made by then, so there is nothing to wait for or to reject");
        }

        if (!Validation(out var validate))
        {
            return null;
        }

        var returned = Returned(out _);
        var response = model.Outcome switch
        {
            Outcome.Decision => respond?.ReturnType,
            Outcome.ResultOfValue => ((INamedTypeSymbol)returned!).TypeArguments[0],
            Outcome.Value => returned,
            _ => null,
        };
        if (response is not null && Unanswerable(response, isSent: route is not null) is { } unanswerable)
        {
            return Fail(type, unanswerable);
        }

        if (Misplaced(response, route, reads, kind) is { } misplaced)
        {
            return Fail(type, misplaced);
        }

        if (!Streamed(response, route, reads, attribute.Named<int>("Stream"), out var stream))
        {
            return null;
        }

        if (keep > TimeSpan.Zero && response is not null && JsonShape.Problem(response) is { } unrepeated)
        {
            return Fail(type, $"is Idempotent, so its response is saved and read again, but it {unrepeated}");
        }

        if (!ETag(response, route, out var etag))
        {
            return null;
        }

        if (!Cached(response, reads, kind, stream, policies, out var cached))
        {
            return null;
        }

        if (compilation.GetTypeByMetadataName("Ryoiki.Success") is { } success)
        {
            Wrapped = new Wrapped(type, _message ?? success, response ?? success);
        }

        return model with
        {
            Traced = DomainParser.Traced(_message).ToEquatable(),
            Behaviors = behaviors.ToEquatable(),
            Feature = new FeatureModel(
                verb,
                route,
                reads,
                response?.FullName() ?? "global::Ryoiki.Success",
                model.Outcome == Outcome.Decision && respond is not null,
                validate,
                (_message?.IsPublic() ?? true) && (response?.IsPublic() ?? true) && type.IsPublic(),
                type.Has("PublicAttribute"),
                policies.ToEquatable(),
                wire.ToEquatable(),
                retries,
                keep.Ticks,
                etag,
                canCheck,
                body,
                stream,
                group,
                cached),
        };
    }

    /// <summary>Checks that a cached response is the right one for everyone who gets it. False if it might not be.</summary>
    private bool Cached(ITypeSymbol? response, bool reads, string kind, string? stream, List<PolicyModel> policies, out CachedModel? cached)
    {
        cached = null;
        if (type.Attribute("CachedAttribute") is not { ConstructorArguments: [{ Value: string duration }, { Kind: TypedConstantKind.Array } named] })
        {
            return true;
        }

        var aggregates = named.Values.Select(value => value.Value as INamedTypeSymbol).ToList();
        var parameters = type.GetMembers().OfType<IMethodSymbol>().SelectMany(method => method.Parameters).ToList();
        var stored = parameters.Select(parameter => parameter.Type is INamedTypeSymbol { TypeArguments: [INamedTypeSymbol aggregate, _] } store
                && (store.IsRyoiki("IAggregateStore`2") || store.IsRyoiki("IWorkflowStore`2")) ? aggregate : null)
            .Concat(parameters.Where(parameter => parameter.Has("LoadAttribute") || parameter.Has("LoadAttribute`1")).Select(parameter => Loaded(parameter.Type)))
            .FirstOrDefault(aggregate => aggregate is not null && !aggregates.Contains(aggregate, SymbolEqualityComparer.Default));

        if ((!reads ? "is [Cached], but it commits. A cached response would leave that out. Only a feature with a Query, or with Verb.Get or Verb.Query, can be cached"
            : response is null ? "is [Cached], but has no response to keep"
            : stream is not null ? "is [Cached], but sends its items one by one, as they come. There is never a whole response to keep"
            : response.IsRyoiki("FileAnswer") ? "is [Cached], but answers with a file, which would fill the memory. Set its ETag or LastModified, so that a client need not load it twice"
            : !Duration.TryParse(duration, out _) ? $"has a [Cached] with an invalid duration '{duration}'. {Duration.Format}"
            : aggregates.Count == 0 ? "has a [Cached] that names no aggregate, so its response would be outdated without anyone noticing. Name everything that it reads"
            : aggregates.FirstOrDefault(aggregate => aggregate?.IsAggregate() != true) is { } other ? $"has a [Cached] that names {other.Name}, which is not an aggregate or a workflow"
            : aggregates.FirstOrDefault(aggregate => !SymbolEqualityComparer.Default.Equals(aggregate!.ContainingAssembly, compilation.Assembly)) is { } foreign
                ? $"has a [Cached] that names {foreign.Name} of another module, whose commits this one does not hear of"
            : parameters.Any(parameter => parameter.Type.IsRyoiki("ICurrentUser"))
                ? "is [Cached], but takes an ICurrentUser. What one user gets would be shown to the next. Decide with a policy who may call it, or put the ID into the message, if anyone may ask for it"
            : parameters.Any(parameter => parameter.Type.IsRyoiki("IWorkContext"))
                ? "is [Cached], but takes an IWorkContext, which tells who has called and what the request brought along. That would be shown to the next. Put what matters into the message"
            : parameters.Select(parameter => parameter.Type).FirstOrDefault(called => called.Name == "Handler" && called.ContainingType?.Has("FeatureAttribute") == true) is { } nested
                ? $"is [Cached], but calls {nested.ContainingType.Name}, whose policies would only be asked for the first caller, and whose reads go unnoticed. Read what it needs from Reads"
            : policies.Any(policy => policy.Scope == PolicyScope.State)
                ? "is [Cached], but has a policy about what is loaded. That would only be asked for the first caller"
            : stored is not null ? $"is [Cached] and reads {stored.Name}, but does not name it, so a change of it would go unnoticed. Add typeof({stored.Name})"
            : _message is not null && JsonShape.Problem(_message) is { } unkeyed ? $"is [Cached], so messages are told apart by their JSON, but its {_message.Name} {unkeyed}"
            : JsonShape.Problem(response) is { } unkept ? $"is [Cached], so its response is written and read again, but it {unkept}"
            : new[] { _message, response }.OfType<ITypeSymbol>().Select(JsonShape.Hidden).FirstOrDefault(found => found is not null) is { } hidden
                ? $"is [Cached], but {hidden.ContainingType.Name}.{hidden.Name} has a [JsonIgnore], so a cached response could be the wrong one or lack it"
            : null) is { } problem)
        {
            Fail(type, problem);
            return false;
        }

        Duration.TryParse(duration, out var time);
        cached = new CachedModel(time.Ticks, aggregates.Select(aggregate => aggregate!.FullName()).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToEquatable());
        return true;

        static INamedTypeSymbol? Loaded(ITypeSymbol loaded) => loaded.AggregateOf()
            ?? (loaded is INamedTypeSymbol { TypeArguments: [var item] } ? item.AggregateOf() : null);
    }

    /// <summary>Finds the property that <c>If-Match</c> fills. False if it cannot.</summary>
    private bool IfMatch(INamedTypeSymbol message, string? route, bool reads, string kind, out string? name)
    {
        name = _ifMatch.FirstOrDefault();
        if (name is null)
        {
            return true;
        }

        var other = _ifMatch.FirstOrDefault(one => one != _ifMatch[0]);
        if ((other is not null ? $"compares If-Match as {name} and as {other}, but a request has only one such header. Name one property, or use Version for what is in the body"
            : route is null ? $"compares {name} with If-Match, but has no route, so there is no header to read. Use [Load(Version = nameof({name}))]"
            : reads ? $"is a {kind}, which nobody can overwrite anything with. So comparing {name} with If-Match has no use"
            : IsInRoute(route, name) ? $"has {name} in its route, but also reads it from If-Match"
            : null) is not { } problem)
        {
            return true;
        }

        Fail(message, problem);
        return false;
    }

    private static bool IsInRoute(string route, string name) =>
        Placeholder.Matches(route).Cast<Match>().Any(placeholder => string.Equals(placeholder.Groups[2].Value, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks what a message takes from elsewhere than the route, JSON and the query string. False if a request cannot have it.</summary>
    private bool Sources(INamedTypeSymbol message, string? route, string? verb, List<WireModel> wire, bool isForm, bool isIdempotent, bool startsOver, out string? body)
    {
        body = null;
        string[] all = ["HeaderAttribute", "CookieAttribute", "RawBodyAttribute"];
        var problems = wire.SelectMany(property =>
        {
            var marks = all.Where(name => DomainParser.Marked(message, name).Any(marked => marked.Name == property.Name)).Select(name => $"[{name.Replace("Attribute", "")}]")
                .Concat(property.Source == WireSource.IfMatch ? ["If-Match"] : []).ToList();
            var isFile = property.Kind is WireKind.File or WireKind.Files;
            return new[]
            {
                marks.Count > 1 ? $"reads {property.Name} from {string.Join(" and ", marks)}. Keep one" : null,
                marks.Count == 1 && route is null ? $"has {marks[0]} on {property.Name}, but no route, so there is no request to read" : null,
                (marks.Count == 1 || isFile) && route is not null && IsInRoute(route, property.Name) ? $"has {property.Name} in its route, but {(isFile ? "that is a file" : $"also {marks[0]} on it")}" : null,
                property.Source is WireSource.Header or WireSource.Cookie && !IsToken(property.Key) ? $"reads {property.Name} from '{property.Key}', which cannot be the name of a header or cookie" : null,
                property is { Source: WireSource.Cookie, Kind: WireKind.List or WireKind.Collection or WireKind.NonEmpty } ? $"reads {property.Name} from a cookie, which has only one value" : null,
                property.Source == WireSource.RawBody && property.Kind is not (WireKind.Bytes or WireKind.Text or WireKind.Stream)
                    ? $"has a [RawBody] on {property.Name}, which must be a byte[], a string or a Stream" : null,
                property is { Kind: WireKind.Stream, Nullable: true } ? $"has a {property.Name} that may be null, but a request always has a Stream, which may be empty" : null,
                property.Kind == WireKind.Stream && isIdempotent ? $"is Idempotent, so it has to know the whole request before it runs. Make {property.Name} a byte[]" : null,
                property.Kind == WireKind.Stream && startsOver ? $"sets RetryOnConflict, but {property.Name} can be read only once, so it would be empty when it starts over. Make it a byte[]" : null,
                (property.Source == WireSource.RawBody || (isFile && route is not null)) && verb is "GET" or "DELETE" ? $"needs a body for {property.Name}, which a {verb} request does not have" : null,
            };
        }).Where(problem => problem is not null).ToList();
        var raw = wire.Where(property => property.Source == WireSource.RawBody).ToList();
        var hasFiles = wire.Any(property => property.Kind is WireKind.File or WireKind.Files);
        var same = wire.Where(property => property.Key is not null).GroupBy(property => (property.Source, property.Key!.ToLowerInvariant())).FirstOrDefault(group => group.Count() > 1);
        var problem = problems.FirstOrDefault()
            ?? (verb == "QUERY" && (isForm || hasFiles) ? "is a form, but no browser sends one with QUERY, and it is not protected like one. Take JSON or a [RawBody], or use Verb.Post"
                : raw.Count > 1 ? $"has {raw.Count} [RawBody] properties, but a request has only one body"
                : raw.Count > 0 && (isForm || hasFiles) ? "reads its body as a form and also as it is. Keep one"
                : same is not null ? $"reads both {string.Join(" and ", same.Select(property => property.Name))} from '{same.First().Key}'"
                : null);
        if (problem is not null)
        {
            Fail(message, problem);
            return false;
        }

        body = raw is [var only] ? only.Kind == WireKind.Stream ? "Stream" : "Raw"
            : (isForm || hasFiles) && route is not null ? "Form"
            : null;
        return true;
    }

    /// <summary>What a name in the headers of HTTP is made of.</summary>
    private static bool IsToken(string? name) => name is { Length: > 0 } && name.All(character =>
        character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || "!#$%&'*+-.^_`|~".IndexOf(character) >= 0);

    /// <summary>Why a response that is more than its data is of no use here.</summary>
    private static string? Misplaced(ITypeSymbol? response, string? route, bool reads, string kind) =>
        response.IsRyoiki("FileAnswer")
            ? route is null ? "returns a FileAnswer, which is an answer to a request, but it has no route"
            : !reads ? "returns a FileAnswer, but commits. Answer with a Location, and send the file from a feature that only reads"
            : null
        : !(response.IsRyoiki("Created") || response.IsRyoiki("Created`1") || response.IsRyoiki("Accepted") || response.IsRyoiki("Accepted`1")) ? null
        : route is null ? $"returns {response!.Name}, which is an answer to a request, but it has no route"
        : reads ? $"is a {kind}, which neither creates nor begins anything. So it cannot answer with {response!.Name}"
        : null;

    /// <summary>Finds the format of a response whose items are sent one by one. False if they cannot be.</summary>
    private bool Streamed(ITypeSymbol? response, string? route, bool reads, int format, out string? stream)
    {
        stream = null;
        if (format == 0)
        {
            return true;
        }

        var isEvents = format == 2;
        var item = response is INamedTypeSymbol { Name: "IAsyncEnumerable", TypeArguments: [var found] } && response.ContainingNamespace.ToDisplayString() == "System.Collections.Generic" ? found : null;
        var data = item is INamedTypeSymbol { Name: "SseItem", TypeArguments: [var inner] } && item.ContainingNamespace.ToDisplayString() == "System.Net.ServerSentEvents" ? inner : null;
        if ((route is null ? "sets Stream, but has no route. Code that calls its Handler gets the items one by one anyway"
            : !reads ? "sets Stream, but commits before the first item is read. Stream it from a feature that only reads"
            : item is null ? "sets Stream, so it must return an IAsyncEnumerable of items, or a Result of it"
            : data is not null && !isEvents ? "returns events, which only Stream = StreamFormat.ServerSentEvents can send"
            : null) is { } problem)
        {
            Fail(type, problem);
            return false;
        }

        stream = $"{(data is not null ? "TypedEvents" : isEvents ? "Events" : "Lines")}<{(data ?? item!).AnnotatedName()}>";
        return true;
    }

    /// <summary>Finds the property of the response that is its <c>ETag</c>. False if it cannot be one.</summary>
    private bool ETag(ITypeSymbol? response, string? route, out string? name)
    {
        name = null;
        var isInside = response.IsRyoiki("Created`1") || response.IsRyoiki("Accepted`1");
        response = isInside ? ((INamedTypeSymbol)response!).TypeArguments[0] : response;
        foreach (var other in type.GetTypeMembers().Where(other => !SymbolEqualityComparer.Default.Equals(other, response) || route is null))
        {
            if (DomainParser.Marked(other, "ETagAttribute").FirstOrDefault() is { } unused)
            {
                Fail(unused, $"has an [ETag] on {other.Name}.{unused.Name}, but {(route is null ? "no route" : $"does not answer with a {other.Name}")}, so nobody would ever see it");
                return false;
            }
        }

        var marked = response is null || route is null ? [] : DomainParser.Marked(response, "ETagAttribute").ToList();
        if (marked is [])
        {
            return true;
        }

        name = (isInside ? "Value." : "") + marked[0].Name.Escaped();
        if ((marked.Count > 1 ? $"has {marked.Count} [ETag] properties in its response, but a response has only one"
            : !DomainParser.IsKey(marked[0].Type.Unwrap().Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated))
                ? $"cannot use {marked[0].Name} as its [ETag]. It must be a whole number such as a version, a string, a Guid, an enum, an ID or a [Value] of one of these"
            : null) is not { } problem)
        {
            return true;
        }

        Fail(type, problem);
        return false;
    }

    /// <summary>Why a response could not be returned, or would lose data on its way to a client.</summary>
    private static string? Unanswerable(ITypeSymbol response, bool isSent)
    {
        if (response.Unwrap().Nullable)
        {
            return $"returns {response.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}, but a response cannot be null. Return a Result and Error.NotFound, or a record that holds it";
        }

        return !response.IsReachable() ? $"returns {response.Name}, which is private, so generated code cannot use it. Make it internal"
            : isSent && !response.IsRyoiki("FileAnswer") && JsonShape.Unwritten(response) is { } problem ? $"returns a response that {problem}"
            : null;
    }

    public static string? Verb(int value) => value switch
    {
        0 => "GET",
        1 => "POST",
        2 => "PUT",
        3 => "PATCH",
        4 => "DELETE",
        5 => "QUERY",
        _ => null,
    };

    /// <summary>Whether a feature only reads. Every other one commits.</summary>
    public static bool Reads(INamedTypeSymbol feature, AttributeData attribute) =>
        attribute.ConstructorArguments is [{ Value: 0 or 5 }, _] || Message(feature)?.Name == "Query";

    private static INamedTypeSymbol? Message(INamedTypeSymbol feature) =>
        feature.GetTypeMembers().FirstOrDefault(nested => nested.Name is "Command" or "Query");

    public HandlerModel? Event()
    {
        var candidates = HandleMethod()?.Parameters.Where(parameter => parameter.Type.Has("EventAttribute")).ToList();
        if (candidates is not [{ Type: INamedTypeSymbol @event }])
        {
            return Fail(type, "needs a static Handle method taking exactly one [Event]");
        }

        _message = @event;
        var attribute = @event.Attribute("EventAttribute")!;
        var everyHost = type.Attribute("OnAttribute")?.Named<bool>("EveryHost") == true;
        return Background(Handle()) is { } model
            ? everyHost && model.Outcome is Outcome.Decision or Outcome.Decisions
                ? Fail(type, "runs on every host, so each of them would save its decision. Decide in a handler that runs once")
            : everyHost && model.Arguments.FirstOrDefault(argument => argument.Kind is ArgumentKind.JobScheduler or ArgumentKind.UnitOfWork) is { } saved
                ? Fail(type, $"runs on every host, so each of them would {(saved.Kind == ArgumentKind.JobScheduler ? "queue the same job" : "save the same")}. Do that in a handler that runs once")
            : everyHost && DomainParser.Marked(@event, "SecretAttribute").FirstOrDefault() is { } secret
                ? Fail(type, $"runs on every host, but {@event.Name}.{secret.Name} is a [Secret], which is removed as soon as the event is handled once. Raise another event without it")
            : everyHost && model.GaveUp is not null
                ? Fail(type, "has a GaveUp, but runs on every host, so each of them could raise the same event. The log says when a host has given up")
            : model.Outcome == Outcome.Decisions
                ? Fail(type, "handles an event, so everything it decides must commit together. Return AllOrNothing() of the list or a tuple, or queue a job for each")
                : model with
                {
                    Kind = HandlerKind.Event,
                    EventName = attribute.ConstructorArguments[0].Value as string ?? "",
                    EventVersion = DomainParser.Version(attribute),
                    EveryHost = everyHost,
                }
            : null;
    }

    public HandlerModel? Job(AttributeData attribute)
    {
        _message = type.GetTypeMembers("Args").FirstOrDefault();
        var cron = attribute.Named<string>("Cron");
        var every = attribute.Named<string>("Every");
        var interval = TimeSpan.Zero;
        if (cron is not null && every is not null)
        {
            return Fail(type, "sets both Cron and Every");
        }

        if (cron is not null && CronParser.Problem(cron) is { } problem)
        {
            return Fail(type, $"has an invalid cron expression '{cron}'; {problem}");
        }

        if (every is not null && !Duration.TryParse(every, out interval))
        {
            return Fail(type, $"has an invalid interval '{every}'. {Duration.Format}");
        }

        var queue = attribute.Named<string>("Queue");
        if (queue is not null && string.IsNullOrWhiteSpace(queue))
        {
            return Fail(type, "is in a queue without a name");
        }

        if (_message is not null && (cron ?? every) is not null)
        {
            return Fail(type, "is recurring, so nothing could supply its Args");
        }

        var timeZone = attribute.Named<string>("TimeZone");
        if (timeZone is not null && (cron is null || string.IsNullOrWhiteSpace(timeZone)))
        {
            return Fail(type, cron is null ? "has a TimeZone without a Cron that it is for" : "has a TimeZone without a name");
        }

        if (!Lasts("UniqueFor", out var uniqueFor) || !Lasts("ExpiresAfter", out var expiresAfter) || !Lasts("Timeout", out var timeout))
        {
            return null;
        }

        if (timeout > TimeSpan.FromDays(49))
        {
            return Fail(type, "has a Timeout of more than 49 days");
        }

        if (expiresAfter > TimeSpan.Zero && _message is null && (cron ?? every) is null)
        {
            return Fail(type, "has an ExpiresAfter, but neither Args nor a schedule, so nothing says when its time is");
        }

        JobKeyModel? key = null;
        if (attribute.Named<string>("Key") is { } name)
        {
            if (_message?.PublicProperties().FirstOrDefault(property => property.Name == name) is not { } property)
            {
                return Fail(type, _message is null
                    ? "has a Key but no Args that it could be in"
                    : $"has the Key '{name}', but its Args have no such property. Use nameof(Args.…)");
            }

            if (!DomainParser.IsKey(property.Type))
            {
                return Fail(type, $"cannot use '{name}' as its Key. {DomainParser.KeyTypes}");
            }

            key = new(property.Name.Escaped(), property.Type.FullName(), attribute.Named<bool>("Unique"), uniqueFor.Ticks);
        }
        else if (attribute.Named<bool>("Unique") || uniqueFor > TimeSpan.Zero)
        {
            return Fail(type, $"sets {(uniqueFor > TimeSpan.Zero ? "UniqueFor" : "Unique")} without a Key that says which jobs are the same");
        }

        var batch = attribute.Named<int>("Batch");
        var list = _message is null ? null : compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyList`1")?.Construct(_message);
        var lists = HandleMethod()?.Parameters.Count(parameter => SymbolEqualityComparer.Default.Equals(parameter.Type, list)) ?? 0;
        if (attribute.NamedArguments.Any(argument => argument.Key == "Batch"))
        {
            if ((batch < 2 ? "has a Batch of less than 2, so each would run alone. Remove it"
                : _message is null ? "has a Batch but no Args that it could collect"
                : uniqueFor > TimeSpan.Zero ? "sets both Batch and UniqueFor. A batch commits at once, so it could not leave out what has already run"
                : lists != 1 ? "runs in batches, so Handle must take one IReadOnlyList<Args>"
                : null) is { } wrong)
            {
                return Fail(type, wrong);
            }

            _batch = list;
        }
        else if (lists > 0)
        {
            return Fail(type, "takes a list of Args, but runs one job at a time. Set Batch, or take Args");
        }

        var handled = Background(Handle());
        if (handled?.Outcome == Outcome.Decisions && _batch is not null)
        {
            return Fail(type, "runs in batches, so everything it decides must commit together. Return AllOrNothing() of the list or a tuple");
        }

        return handled is { } model
            ? model with
            {
                Kind = HandlerKind.Job,
                Job = new(
                    attribute.ConstructorArguments.FirstOrDefault().Value as string ?? type.Name, cron, interval.Ticks, timeZone, queue,
                    _message?.IsPublic() ?? false, key, expiresAfter.Ticks, timeout.Ticks, batch),
            }
            : null;

        bool Lasts(string property, out TimeSpan duration)
        {
            duration = TimeSpan.Zero;
            var text = attribute.Named<string>(property);
            if (text is null || Duration.TryParse(text, out duration))
            {
                return true;
            }

            Fail(type, $"has an invalid {property} '{text}'. {Duration.Format}");
            return false;
        }
    }

    /// <summary>
    /// The behaviors that a type's own attributes stand for. A module can have any of them. For anything else an attribute without a
    /// behavior that fits would do nothing.
    /// </summary>
    public static List<BehaviorModel>? Behaviors(INamedTypeSymbol type, Action<ISymbol, string>? report)
    {
        var behaviors = new List<BehaviorModel>();
        foreach (var attribute in type.GetAttributes())
        {
            var before = behaviors.Count;
            foreach (var marker in attribute.AttributeClass?.Attributes("BehaviorAttribute") ?? [])
            {
                if (marker.ConstructorArguments.FirstOrDefault().Value is not INamedTypeSymbol { IsGenericType: true } behavior
                    || BehaviorFit.Kind(behavior.OriginalDefinition) is not { } kind)
                {
                    report?.Invoke(type, $"{type.Name} uses [{attribute.AttributeClass!.Name}], whose behavior must be an open generic class: {BehaviorFit.Shapes}");
                    return null;
                }

                var name = behavior.OriginalDefinition.FullName();
                behaviors.Add(new BehaviorModel(name.Substring(0, name.LastIndexOf('<')), kind));
            }

            var unfit = type.Has("FeatureAttribute") ? BehaviorKind.Work : BehaviorKind.Feature;
            if (behaviors.Count > before && !type.Has("ModuleAttribute") && behaviors.Skip(before).All(behavior => behavior.Kind == unfit))
            {
                report?.Invoke(type, $"{type.Name} uses [{attribute.AttributeClass!.Name}], which is only for {(unfit == BehaviorKind.Work ? "event handlers, jobs and workflows" : "features")}. Its behavior can be one of these: {BehaviorFit.Shapes}");
                return null;
            }
        }

        return behaviors;
    }

    private HandlerModel? Background(HandlerModel? model)
    {
        if (Checked(model) is not { } handler || Behaviors(type, report) is not { } behaviors)
        {
            return null;
        }

        if ((_batch ?? _message ?? compilation.GetTypeByMetadataName("Ryoiki.Success")) is { } message)
        {
            Wrapped = new Wrapped(type, message, null);
        }

        return handler with { Behaviors = behaviors.ToEquatable(), Traced = DomainParser.Traced(_message).ToEquatable() };
    }

    private HandlerModel? Checked(HandlerModel? model) => model?.Outcome is Outcome.Value or Outcome.ResultOfValue
        ? Fail(type, "runs in the background, so Handle must return Result, a Decision, Decisions, or nothing")
        : model?.Arguments.FirstOrDefault(argument => argument.Load?.Version is not null) is { } versioned
            ? Fail(type, $"runs in the background, so if '{versioned.Name}' had another version it would be tried again and again. Compare what matters in Handle")
        : model is not null && FailureRules(type, report) is { } rules && GaveUp(out var arguments)
            ? model with { OnError = rules.ToEquatable(), GaveUp = arguments }
            : null;

    /// <summary>What the <c>[OnError]</c> attributes of a handler, job or workflow say, or null if one of them cannot work.</summary>
    public static IEnumerable<FailureRuleModel>? FailureRules(INamedTypeSymbol type, Action<ISymbol, string>? report)
    {
        string[] reactions = ["Retry", "GiveUp", "Skip", "Pause"];
        var rules = new List<FailureRuleModel>();
        foreach (var attribute in type.GetAttributes())
        {
            var exception = attribute.AttributeClass.IsRyoiki("OnErrorAttribute`1") ? attribute.AttributeClass!.TypeArguments[0] : null;
            if (exception is null && !attribute.AttributeClass.IsRyoiki("OnErrorAttribute"))
            {
                continue;
            }

            var code = exception is null ? attribute.ConstructorArguments.FirstOrDefault().Value as string : null;
            var reaction = attribute.ConstructorArguments.LastOrDefault().Value is int value && value >= 0 && value < reactions.Length ? reactions[value] : null;
            var pause = attribute.Named<string>("For");
            var length = TimeSpan.Zero;
            var problem =
                exception?.IsReachable() == false ? $"has an [OnError] for {exception.Name}, which is private, so generated code cannot use it. Make it internal"
                : exception is null && string.IsNullOrWhiteSpace(code) ? "has an [OnError] without a code"
                : reaction is null ? "has an [OnError] with an unknown reaction"
                : reaction == "Pause" && pause is null ? "pauses its queue, but does not say for how long. Add For = \"00:05:00\""
                : reaction != "Pause" && pause is not null ? $"says For = \"{pause}\" for Reaction.{reaction}, but only a pause takes time"
                : pause is not null && !Duration.TryParse(pause, out length) ? $"has an invalid duration '{pause}'. {Duration.Format}"
                : rules.Any(rule => rule.Exception == exception?.FullName() && rule.Code == code) ? $"has two rules for {exception?.Name ?? code}"
                : null;
            if (problem is not null)
            {
                report?.Invoke(type, $"{type.Name} {problem}");
                return null;
            }

            rules.Add(new FailureRuleModel(exception?.FullName(), code, reaction!, length.Ticks));
        }

        return rules;
    }

    /// <summary>Reads the method that makes an event of having given up. False if it cannot be called.</summary>
    private bool GaveUp(out string? arguments)
    {
        arguments = null;
        var methods = type.GetMembers("GaveUp").OfType<IMethodSymbol>().ToList();
        if (methods is [])
        {
            return true;
        }

        var names = methods[0].Parameters.Select(parameter =>
            SymbolEqualityComparer.Default.Equals(parameter.Type, _message) ? "message" : parameter.Type.IsRyoiki("Failure") ? "failure" : null).ToList();
        if (methods is not [{ IsStatic: true, IsGenericMethod: false }] || names.Contains(null) || names.Distinct().Count() < names.Count
            || !(methods[0].ReturnType.IsRyoiki("IEvent") || methods[0].ReturnType.Has("EventAttribute")))
        {
            Fail(methods[0], $"must declare GaveUp once, as static IEvent? GaveUp({(_message is null ? "" : $"{_message.Name} message, ")}Failure failure)");
            return false;
        }

        arguments = string.Join(", ", names);
        return true;
    }

    private IMethodSymbol? HandleMethod() =>
        type.GetMembers("Handle").OfType<IMethodSymbol>().Where(method => method.IsStatic).ToList() is [var single] ? single : null;

    private ITypeSymbol? Returned(out bool isAsync)
    {
        (var returned, isAsync) = HandleMethod()!.ReturnType.UnwrapTask();
        return returned;
    }

    private HandlerModel? Handle()
    {
        if (HandleMethod() is not { } method)
        {
            return Fail(type, "needs exactly one static Handle method");
        }

        if (method.IsGenericMethod)
        {
            return Fail(method, $"has a generic Handle, but generated code would not know what to use for {method.TypeParameters[0].Name}");
        }

        if (_message?.IsReachable() == false)
        {
            return Fail(_message, $"takes {_message.Name}, which is private, so generated code cannot use it. Make it internal");
        }

        foreach (var parameter in method.Parameters)
        {
            if (Argument(parameter, allowLoad: true) is not { } argument)
            {
                return null;
            }

            _arguments.Add(argument);
        }

        var returned = Returned(out var isAsync);
        var (outcome, decided) = returned switch
        {
            null => (Outcome.Nothing, []),
            INamedTypeSymbol decision when CommitsAtOnce(decision) => (Outcome.Decision, [decision]),
            INamedTypeSymbol { IsTupleType: true } tuple when tuple.TupleElements.All(element => CommitsAtOnce(element.Type)) =>
                (Outcome.Decision, [.. tuple.TupleElements.Select(element => (INamedTypeSymbol)element.Type)]),
            INamedTypeSymbol
            {
                Name: "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" or "List",
                TypeArguments: [INamedTypeSymbol decision],
            } when decision.IsRyoiki("Decision`1") => (Outcome.Decisions, [decision]),
            _ when returned.IsRyoiki("Result") => (Outcome.Result, []),
            _ when returned.IsRyoiki("Result`1") => (Outcome.ResultOfValue, []),
            _ => (Outcome.Value, (INamedTypeSymbol[])[]),
        };

        if (decided.Select(decision => decision.TypeArguments[0].Subject()).FirstOrDefault(state => state.AggregateOf()?.IdType() is null) is { } unknown)
        {
            return Fail(method, $"returns a Decision about {unknown.Name}, which is not an aggregate or one of its states");
        }

        if (outcome is Outcome.Value or Outcome.ResultOfValue && HoldsState(returned!))
        {
            return Fail(method, "returns domain state that would never be saved. Return the Decision itself, or a response made from the state");
        }

        if (outcome == Outcome.Decisions && _arguments.FirstOrDefault(argument => argument.Load is { IsList: false }) is { } single)
        {
            return Fail(method, $"returns a list of decisions, which commit one by one, so '{single.Name}' could change in between. Return AllOrNothing() of the list or a tuple, which commit at once, or queue a job for each");
        }

        return new HandlerModel(
            type.Declaration(),
            HandlerKind.Feature,
            _message?.FullName(),
            _arguments.ToEquatable(),
            outcome,
            isAsync,
            decided.Select(decision =>
            {
                var state = decision.TypeArguments[0];
                var aggregate = state.Subject().AggregateOf()!;
                return new DecidedModel(
                    state.FullName(), aggregate.FullName(), aggregate.IdType()!.FullName(),
                    decision.IsRyoiki("AllOrNothing`1"), state.IsRyoiki("Removed`1"));
            }).ToEquatable());
    }

    private static bool CommitsAtOnce(ITypeSymbol type) => type.IsRyoiki("Decision`1") || type.IsRyoiki("AllOrNothing`1");

    private static bool HoldsState(ITypeSymbol type) =>
        type.AggregateOf() is not null
        || type.IsRyoiki("Decision`1")
        || (type is INamedTypeSymbol named && named.TypeArguments.Any(HoldsState))
        || (type is IArrayTypeSymbol array && HoldsState(array.ElementType));

    private ArgumentModel? Argument(IParameterSymbol parameter, bool allowLoad)
    {
        var load = parameter.GetAttributes().FirstOrDefault(attribute =>
            attribute.AttributeClass.IsRyoiki("LoadAttribute") || attribute.AttributeClass.IsRyoiki("LoadAttribute`1"));
        if (load is not null)
        {
            return !allowLoad ? FailArgument(parameter, "cannot use [Load] here")
                : Load(parameter, load) is { } model
                    ? new ArgumentModel(parameter.Name, parameter.Type.FullName(), ArgumentKind.Loaded, model)
                    : null;
        }

        var kind = parameter.Type switch
        {
            _ when SymbolEqualityComparer.Default.Equals(parameter.Type, _batch ?? _message) => ArgumentKind.Message,
            _ when _batch is not null && SymbolEqualityComparer.Default.Equals(parameter.Type, _message) => null,
            { Name: "CancellationToken" } => ArgumentKind.Token,
            var service when service.IsRyoiki("IJobScheduler") => ArgumentKind.JobScheduler,
            var service when service.IsRyoiki("IUnitOfWork") => ArgumentKind.UnitOfWork,
            _ => (ArgumentKind?)ArgumentKind.Service,
        };
        return kind is null
            ? FailArgument(parameter, "is a single message, but the job runs in batches. Take IReadOnlyList<Args>")
            : new ArgumentModel(parameter.Name, parameter.SourceName(compilation), kind.Value);
    }

    private LoadModel? Load(IParameterSymbol parameter, AttributeData attribute)
    {
        var isList = parameter.Type is INamedTypeSymbol { Name: "IReadOnlyList", TypeArguments.Length: 1 };
        var state = isList ? ((INamedTypeSymbol)parameter.Type).TypeArguments[0] : parameter.Type;
        if (state.AggregateOf() is not { } aggregate || aggregate.IdType() is not { } id)
        {
            return FailLoad(parameter, "must be an aggregate, one of its states, or an IReadOnlyList of them");
        }

        var max = attribute.Named<int>("Max");
        var properties = _batch is null ? _message?.PublicProperties().ToList() ?? [] : [];
        var isOptional = !isList && parameter.NullableAnnotation == NullableAnnotation.Annotated;
        var (version, ifMatch) = (attribute.Named<string>("Version"), attribute.Named<string>("IfMatch"));
        if (version is not null && ifMatch is not null)
        {
            return FailLoad(parameter, "sets both Version and IfMatch. Keep Version if the version is in the body, or IfMatch if it is in the header");
        }

        if ((version ?? ifMatch) is { } seen)
        {
            if (isList)
            {
                return FailLoad(parameter, $"loads a list, whose items have a version each, so {(version is null ? "IfMatch" : "Version")} does not apply");
            }

            if (properties.FirstOrDefault(property => property.Name == seen)?.Type.Unwrap() is not ({ SpecialType: SpecialType.System_Int64 }, var mayBeNull))
            {
                return FailLoad(parameter, $"needs a property {seen} of type long or long? on the message to compare the version with");
            }

            if (isOptional && !mayBeNull)
            {
                return FailLoad(parameter, $"may be null, but {seen} always holds a version, so nothing could ever be created. Make it a long?");
            }

            if (ifMatch is not null)
            {
                _ifMatch.Add(ifMatch);
            }
        }

        if (attribute.AttributeClass!.TypeArguments.FirstOrDefault() is not INamedTypeSymbol specification)
        {
            if (isList)
            {
                return FailLoad(parameter, "loads a list, which needs a specification: [Load<TSpecification>(Max = ...)]");
            }

            if (_batch is not null)
            {
                return FailLoad(parameter, "would be loaded by the ID in a message, but a batch has many. Load a list with a specification that a static method builds from the batch");
            }

            var key = attribute.Named<string>("Key");
            var ids = properties.Where(property =>
                SymbolEqualityComparer.Default.Equals(property.Type, id) && (key is null || property.Name == key)).ToList();
            return ids is [var single]
                ? Model(byId: true, $"message.{single.Name.Escaped()}", null, [])
                : FailLoad(parameter, ids.Count == 0
                    ? $"needs {(key is null ? "a" : $"the {key}")} property of type {id.Name} on the message to load by"
                    : $"could be loaded by any of {ids.Count} {id.Name} properties; choose one with Key");
        }

        if (isList != max > 0)
        {
            return FailLoad(parameter, isList ? "loads a list, so it must set Max" : "loads one item, so Max does not apply");
        }

        if (!SymbolEqualityComparer.Default.Equals(DomainParser.Target(specification), state))
        {
            return FailLoad(parameter, $"is a {state.Name}, but {specification.Name} is about {DomainParser.Target(specification)?.Name ?? "nothing"}");
        }

        var builders = type.GetMembers().OfType<IMethodSymbol>()
            .Where(method => method.IsStatic && SymbolEqualityComparer.Default.Equals(method.ReturnType, specification)).ToList();
        if (builders.Count > 1)
        {
            return FailLoad(parameter, $"has several methods that build {specification.Name}; keep one");
        }

        if (builders is [var builder])
        {
            var arguments = builder.Parameters.Select(argument => Argument(argument, allowLoad: false)).ToList();
            return arguments.Any(argument => argument is null) ? null : Model(false, null, builder.Name, arguments!);
        }

        var values = new List<string>();
        foreach (var needed in specification.PrimaryParameters())
        {
            if (properties.FirstOrDefault(property => property.Name == needed.Name
                && SymbolEqualityComparer.IncludeNullability.Equals(property.Type, needed.Type)) is not { } match)
            {
                return FailLoad(parameter, $"cannot fill {specification.Name}.{needed.Name} from the message; add a static method that returns {specification.Name}");
            }

            values.Add($"message.{match.Name.Escaped()}");
        }

        return Model(false, $"new {specification.FullName()}({string.Join(", ", values)})", null, []);

        LoadModel Model(bool byId, string? expression, string? builder, IEnumerable<ArgumentModel> arguments) => new(
            aggregate.FullName(), id.FullName(), state.FullName(), isList, isOptional, max, byId, expression, builder?.Escaped(),
            arguments.ToEquatable(), (version ?? ifMatch) is { } compared ? $"message.{compared.Escaped()}" : null, ifMatch is not null);
    }

    /// <summary>Finds the group of the endpoint, if it has one. False if it cannot be in it.</summary>
    private bool Group(AttributeData attribute, string? route, out GroupModel? model)
    {
        model = null;
        if (attribute.Named<ITypeSymbol>("Group") is not { } named)
        {
            return true;
        }

        var group = named as INamedTypeSymbol;
        if ((route is null ? $"is in the group {named.Name}, but a group is for endpoints and it has no route"
            : group?.Attribute("FeatureGroupAttribute") is null ? $"is in the group {named.Name}, which has no [FeatureGroup]"
            : null) is { } problem)
        {
            Fail(type, problem);
            return false;
        }

        // What is wrong with a group is said there, unless that is in another assembly.
        var isElsewhere = !SymbolEqualityComparer.Default.Equals(group!.ContainingAssembly, compilation.Assembly);
        if (GroupPolicies(group, isElsewhere && report is not null ? (_, message) => Fail(type, $"cannot be in its group. {message}") : null) is not { } policies)
        {
            return false;
        }

        if (group.GetAttributes().Where(IsRequire).Select(require => require.AttributeClass!.TypeArguments[0])
            .FirstOrDefault(policy => !compilation.IsSymbolAccessibleWithin(policy, compilation.Assembly)) is { } hidden)
        {
            Fail(type, $"is in the group {group.Name}, whose policy {hidden.Name} is internal to {hidden.ContainingAssembly.Name}. Make it public");
            return false;
        }

        model = new(group.FullName(), Prefix(group), policies.ToEquatable());
        return true;
    }

    /// <summary>What comes before the routes in a group. Empty if it is none.</summary>
    public static string Prefix(ITypeSymbol? group) =>
        (group?.Attribute("FeatureGroupAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? "").TrimEnd('/');

    /// <summary>The policies that every endpoint of the group asks. Null if they, or anything else about the group, cannot be used.</summary>
    public static IEnumerable<PolicyModel>? GroupPolicies(INamedTypeSymbol group, Action<ISymbol, string>? report)
    {
        var prefix = Prefix(group);
        var problem =
            group.Unnameable(isUsed: true)
            ?? (prefix.Length > 0 && prefix[0] != '/' ? $"has the prefix '{prefix}', which must start with '/'"
            : prefix.IndexOfAny(['{', '}', '?', '*']) >= 0 ? $"has a placeholder in its prefix '{prefix}'. Put it into the routes of its features, whose messages can hold it"
            : null);
        if (problem is not null)
        {
            report?.Invoke(group, $"{group.Name} {problem}");
            return null;
        }

        return CallerPolicies(group, "group", report);
    }

    private static bool IsRequire(AttributeData attribute) => attribute.AttributeClass.IsRyoiki("RequireAttribute`1");

    private List<PolicyModel>? Policies()
    {
        var policies = new List<PolicyModel>();
        foreach (var attribute in type.GetAttributes().Where(IsRequire))
        {
            var policy = attribute.AttributeClass!.TypeArguments[0];
            if (!policy.IsReachable())
            {
                Fail(type, $"requires {policy.Name}, which is private, so generated code cannot use it. Make it internal");
                return null;
            }

            var contracts = policy.AllInterfaces.Where(contract => IsAboutThis(contract)).ToList();
            foreach (var argument in _arguments.Where(argument => argument.Load is { IsList: true }))
            {
                if (contracts.Any(contract => IsAbout(contract, argument.Load!)))
                {
                    Fail(type, $"requires {policy.Name}, which would not see the list '{argument.Name}'. Put the rule in its specification, or load it in another feature");
                    return null;
                }
            }

            if (_arguments.FirstOrDefault(argument => argument.Load is { IsOptional: true } load && contracts.Any(contract => IsAbout(contract, load))) is { } optional)
            {
                Fail(type, $"requires {policy.Name}, which could not be asked if there is no '{optional.Name}'. Put the rule in a specification, or decide it in Handle");
                return null;
            }

            var models = contracts.SelectMany(contract => Policy(policy, contract)).ToList();
            if (models.Count == 0)
            {
                Fail(type, $"requires {policy.Name}, which must implement IPolicy, IPolicy<{_message?.Name ?? "TMessage"}> or IPolicy<{_message?.Name ?? "TMessage"}, TState> for a loaded state");
                return null;
            }

            if (contracts.FirstOrDefault(contract => !Policy(policy, contract).Any() && !IsAboutOthers(contract, contracts)) is { } unasked)
            {
                Fail(type, $"requires {policy.Name}, which also decides about a {unasked.TypeArguments[1].Name}, but no parameter is loaded as exactly that. Load it, or use another policy");
                return null;
            }

            policies.AddRange(models);
        }

        return policies;
    }

    /// <summary>The policies of a module, which every endpoint in it asks first. Such a policy can only decide from the caller.</summary>
    public static IEnumerable<PolicyModel>? ModulePolicies(INamedTypeSymbol module, Action<ISymbol, string>? report) =>
        CallerPolicies(module, "module", report);

    private static List<PolicyModel>? CallerPolicies(INamedTypeSymbol owner, string kind, Action<ISymbol, string>? report)
    {
        var policies = new List<PolicyModel>();
        foreach (var attribute in owner.GetAttributes().Where(IsRequire))
        {
            var policy = attribute.AttributeClass!.TypeArguments[0];
            var problem =
                !policy.IsReachable() ? "which is private, so generated code cannot use it. Make it internal"
                : policy.AllInterfaces.Where(IsPolicy).ToList() is not [{ Arity: 0 } contract] ? $"which must implement IPolicy and no other policy. A {kind} has no message or state to decide from"
                : null;
            if (problem is not null)
            {
                report?.Invoke(owner, $"{owner.Name} requires {policy.Name}, {problem}");
                return null;
            }

            policies.Add(new PolicyModel(policy.FullName(), "global::Ryoiki.IPolicy", PolicyScope.User, null, null));
        }

        return policies;
    }

    private static bool IsPolicy(INamedTypeSymbol contract) =>
        contract.IsRyoiki("IPolicy") || contract.IsRyoiki("IPolicy`1") || contract.IsRyoiki("IPolicy`2");

    /// <summary>A contract about any message that this one can stand for, such as <c>object</c>, is about this one too.</summary>
    private bool IsAboutThis(INamedTypeSymbol contract) => IsPolicy(contract) && (contract.Arity == 0
        || (_message is not null && compilation.ClassifyCommonConversion(_message, contract.TypeArguments[0]) is { IsImplicit: true } conversion
            && (conversion.IsIdentity || conversion.IsReference)));

    /// <summary>
    /// Whether nothing is overlooked if this contract is not asked: it is also about other messages, whose features load
    /// another state, and the same policy decides about what this one loads.
    /// </summary>
    private bool IsAboutOthers(INamedTypeSymbol contract, List<INamedTypeSymbol> contracts)
    {
        if (SymbolEqualityComparer.Default.Equals(contract.TypeArguments[0], _message))
        {
            return false;
        }

        var aggregate = contract.TypeArguments[1].AggregateOf()?.FullName();
        var loaded = _arguments.Where(argument => argument.Load?.Aggregate == aggregate).ToList();
        return loaded.Count > 0 && loaded.All(argument => contracts.Any(other => IsAbout(other, argument.Load!)));
    }

    private static bool IsAbout(INamedTypeSymbol contract, LoadModel load) =>
        contract.IsRyoiki("IPolicy`2") && contract.TypeArguments[1].FullName() == load.State;

    /// <summary>One check per contract, and for a contract about a state one per aggregate loaded in it, so none is skipped.</summary>
    private IEnumerable<PolicyModel> Policy(ITypeSymbol policy, INamedTypeSymbol contract) => contract.Arity switch
    {
        0 => [new PolicyModel(policy.FullName(), contract.FullName(), PolicyScope.User, null, null)],
        1 => [new PolicyModel(policy.FullName(), contract.FullName(), PolicyScope.Message, null, null)],
        _ => _arguments.Where(argument => argument.Load is { IsList: false } load && IsAbout(contract, load))
            .Select(argument => new PolicyModel(policy.FullName(), contract.FullName(), PolicyScope.State, argument.Load!.State, argument.Name)),
    };

    /// <summary>Reads the <c>Validate</c> method. False if it cannot be called.</summary>
    private bool Validation(out ValidateModel? validate)
    {
        validate = null;
        var methods = type.GetMembers("Validate").OfType<IMethodSymbol>().ToList();
        if (methods is [])
        {
            return true;
        }

        // Others may be about a part of the message.
        var about = methods.Where(method => method.Parameters.Any(IsMessage)).ToList();
        if (about is not [{ IsStatic: true, IsGenericMethod: false } method] || method.Parameters.Count(IsMessage) != 1 || Returns(method) is not { } returns)
        {
            return Refuse(about.FirstOrDefault() ?? methods[0], "must declare Validate once, as static IEnumerable<Violation> Validate(message), and may take services after it. To wait for something, return an IAsyncEnumerable<Violation> or a Task of the sequence");
        }

        var arguments = new List<ArgumentModel>();
        foreach (var parameter in method.Parameters)
        {
            if (Argument(parameter, allowLoad: false) is not { } argument)
            {
                return false;
            }

            if (argument.Kind is ArgumentKind.JobScheduler or ArgumentKind.UnitOfWork)
            {
                return Refuse(parameter, $"takes an {parameter.Type.Name} in Validate, which only looks and changes nothing. Do it in Handle");
            }

            arguments.Add(argument);
        }

        validate = new ValidateModel(
            arguments.ToEquatable(), arguments.Any(argument => argument.Kind == ArgumentKind.Service), returns.IsAsync, returns.IsStream);
        return true;

        bool IsMessage(IParameterSymbol parameter) => SymbolEqualityComparer.Default.Equals(parameter.Type, _message);

        static (bool IsAsync, bool IsStream)? Returns(IMethodSymbol method)
        {
            var (returned, isAsync) = method.ReturnType.UnwrapTask();
            return Violations(returned, "IEnumerable") ? (isAsync, false)
                : !isAsync && Violations(returned, "IAsyncEnumerable") ? (false, true)
                : null;
        }

        static bool Violations(ITypeSymbol? returned, string sequence) => returned?.AllInterfaces.Cast<ITypeSymbol>().Append(returned).Any(contract =>
            contract is INamedTypeSymbol { TypeArguments: [var item] } && contract.Name == sequence && item.IsRyoiki("Violation")) == true;

        bool Refuse(ISymbol symbol, string problem)
        {
            Fail(symbol, problem);
            return false;
        }
    }

    private static string? RouteProblem(string route, List<WireModel> wire)
    {
        if (!route.StartsWith("/", StringComparison.Ordinal))
        {
            return $"has the route '{route}', which must start with '/'";
        }

        var rest = Placeholder.Replace(route, "");
        if (rest.IndexOfAny(['{', '}']) >= 0)
        {
            return $"has a malformed route '{route}'";
        }

        var missing = Placeholder.Matches(route).Cast<Match>().Select(match => match.Groups[2].Value)
            .FirstOrDefault(name => !wire.Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)));
        return missing is null ? null : $"has {{{missing}}} in its route, but its message has no such property";
    }

    /// <summary>
    /// What routing sees of a route: placeholder names and case make no difference, constraints do. The argument of one, such
    /// as a regular expression, keeps its case.
    /// </summary>
    public static string RouteShape(string route)
    {
        var shape = new StringBuilder();
        var end = 0;
        foreach (Match match in Placeholder.Matches(route))
        {
            var constraints = match.Groups[3].Value;
            shape.Append(route.Substring(end, match.Index - end).ToLowerInvariant()).Append('{').Append(match.Groups[1].Value)
                .Append(constraints.Contains('(') ? constraints : constraints.ToLowerInvariant()).Append('}');
            end = match.Index + match.Length;
        }

        return shape.Append(route.Substring(end).ToLowerInvariant()).ToString().TrimEnd('/');
    }

    private static bool IsNested(WireModel wire) =>
        wire.Kind is WireKind.Object or WireKind.Json or WireKind.Change
        || (wire.Kind is WireKind.List or WireKind.Collection or WireKind.NonEmpty && wire.Children.Any(IsNested));

    /// <summary>The first property that the serializer could not create, or that has the name of another one. JSON ignores the case.</summary>
    private static string? Unreadable(WireModel wire) =>
        wire.Problem is { } problem ? $"{wire.Name} {problem}"
        : wire.Children.Select(Unreadable).FirstOrDefault(found => found is not null) ?? Twins(wire.Children);

    private static string? Twins(IEnumerable<WireModel> properties) =>
        properties.GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(same => same.Count() > 1) is { } twins
            ? $"{string.Join(" and ", twins.Select(twin => twin.Name))} differ only in case, which a request does not. Choose another name"
            : null;

    /// <summary>A property whose default is an empty struct, NaN or infinite. The framework fails on it, and with it the whole document.</summary>
    private static WireModel? Unwritable(WireModel wire) =>
        wire.Default is { } value && (value.StartsWith("default(", StringComparison.Ordinal) || value.EndsWith("NaN)", StringComparison.Ordinal) || value.EndsWith("Infinity)", StringComparison.Ordinal))
            ? wire
            : wire.Children.Select(Unwritable).FirstOrDefault(found => found is not null);

    private HandlerModel? Fail(ISymbol symbol, string problem)
    {
        report?.Invoke(symbol, $"{type.Name} {problem}");
        return null;
    }

    private ArgumentModel? FailArgument(ISymbol parameter, string problem)
    {
        report?.Invoke(parameter, $"{type.Name}: '{parameter.Name}' {problem}");
        return null;
    }

    private LoadModel? FailLoad(ISymbol parameter, string problem)
    {
        report?.Invoke(parameter, $"{type.Name}: '{parameter.Name}' {problem}");
        return null;
    }
}

internal static class WireParser
{
    private const int MaxDepth = 8;

    /// <summary>A property that code could set, but a request could not.</summary>
    public static IPropertySymbol? Ignored(INamedTypeSymbol message) =>
        message.SetApart().FirstOrDefault(property => property.SetMethod!.DeclaredAccessibility == Accessibility.Public);

    /// <summary>A property of the message itself, which can come from anywhere in the request.</summary>
    public static WireModel Input(IParameterSymbol parameter)
    {
        var model = Property(parameter);
        if (Marked(parameter, "HeaderAttribute") is { } header)
        {
            return model with { Source = WireSource.Header, Key = header.ConstructorArguments.FirstOrDefault().Value as string };
        }

        if (Marked(parameter, "CookieAttribute") is { } cookie)
        {
            return model with { Source = WireSource.Cookie, Key = cookie.ConstructorArguments.FirstOrDefault().Value as string };
        }

        var type = parameter.Type.Unwrap().Type;
        if (Marked(parameter, "RawBodyAttribute") is not null)
        {
            var kind = type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte } ? WireKind.Bytes
                : type.SpecialType == SpecialType.System_String ? WireKind.Text
                : type.Name == "Stream" && type.ContainingNamespace.ToDisplayString() == "System.IO" ? WireKind.Stream
                : WireKind.Json;
            return model with { Source = WireSource.RawBody, Kind = kind, Problem = null, Default = null, Children = default };
        }

        return IsFile(type) ? model with { Kind = WireKind.File, Problem = null }
            : type is INamedTypeSymbol { Name: "IReadOnlyList", TypeArguments: [var item] } && IsFile(item) ? model with { Kind = WireKind.Files, Problem = null }
            : model;
    }

    public static bool IsFile(ITypeSymbol type) => type.Name == "IFormFile" && type.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Http";

    private static AttributeData? Marked(IParameterSymbol parameter, string name) => parameter.Attribute(name)
        ?? parameter.ContainingType.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault()?.Attribute(name);

    public static WireModel Property(IParameterSymbol parameter, int depth = 0) =>
        Property(parameter.Name, parameter.Type, depth) with { Default = Default(parameter) };

    /// <summary>A default of null needs no code, and one that the type does not allow counts as none. So does an empty ID.</summary>
    private static string? Default(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue)
        {
            return null;
        }

        var (type, nullable) = parameter.Type.Unwrap();
        if (parameter.ExplicitDefaultValue is not { } value)
        {
            return nullable || !type.IsValueType || type.Has("IdAttribute") || type.IsRyoiki("Change`1") ? null : $"default({type.FullName()})";
        }

        var literal = value switch
        {
            double.NaN or float.NaN => "double.NaN",
            double.PositiveInfinity or float.PositiveInfinity => "double.PositiveInfinity",
            double.NegativeInfinity or float.NegativeInfinity => "double.NegativeInfinity",
            decimal number => number.ToString(CultureInfo.InvariantCulture) + "M",
            float number => number.ToString("R", CultureInfo.InvariantCulture) + "F",
            double number => number.ToString("R", CultureInfo.InvariantCulture) + "D",
            _ => SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false),
        };
        return $"({type.FullName()}{(nullable ? "?" : "")})({literal})";
    }

    private static WireModel Property(string name, ITypeSymbol declared, int depth)
    {
        var model = Read(name, declared, depth);
        return model.Kind == WireKind.Json ? model with { Problem = JsonShape.Unread(declared) } : model;
    }

    private static WireModel Read(string name, ITypeSymbol declared, int depth)
    {
        var (type, nullable) = declared.Unwrap();
        var model = new WireModel(name, type.FullName(), nullable, type.IsValueType, WireKind.Json, "", default);

        if (type.Has("IdAttribute"))
        {
            return model with { Kind = WireKind.Id };
        }

        if (type.Attribute("ValueAttribute`1") is { AttributeClass.TypeArguments: [var primitive] })
        {
            return model with { Kind = WireKind.Value, Primitive = primitive.FullName() };
        }

        if (type.TypeKind == TypeKind.Enum || DomainParser.IsPrimitive(type))
        {
            return model with { Kind = WireKind.Scalar };
        }

        if (type is INamedTypeSymbol { TypeArguments: [var changed] } && type.IsRyoiki("Change`1"))
        {
            return model with { Kind = WireKind.Change, Children = new[] { Property(name, changed, depth + 1) }.ToEquatable() };
        }

        if (depth >= MaxDepth)
        {
            return model;
        }

        if (List(type) is var (kind, item))
        {
            // The readers refuse null items, so a list that wants them is left to the serializer. So is one whose items are.
            var child = Property(name, item, depth + 1);
            return child.Kind == WireKind.Json || (child.Nullable && (kind == WireKind.Collection || child.IsStruct))
                ? model
                : model with { Kind = kind, Children = new[] { child }.ToEquatable() };
        }

        if (type is not INamedTypeSymbol named)
        {
            return model;
        }

        // The serializer also fills what is not a parameter.
        var parameters = named is { IsRecord: true, IsAbstract: false, IsValueType: false } && Ignored(named) is null
            ? named.PrimaryParameters() : [];
        return parameters.IsEmpty
            ? model
            : model with
            {
                Kind = WireKind.Object,
                Children = parameters.Select(parameter => Property(parameter, depth + 1)).ToEquatable(),
            };
    }

    /// <summary>A collection is anything that a collection expression can create. JSON has a format of its own for bytes.</summary>
    private static (WireKind Kind, ITypeSymbol Item)? List(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol { Rank: 1, ElementType: { SpecialType: not SpecialType.System_Byte } item } => (WireKind.Collection, item),
        INamedTypeSymbol { TypeArguments: [var item] } when type.IsRyoiki("NonEmpty`1") => (WireKind.NonEmpty, item),
        INamedTypeSymbol { TypeArguments: [var item] }
            when type.ContainingNamespace.ToDisplayString() is "System.Collections.Generic" or "System.Collections.Immutable" => type.Name switch
            {
                "IReadOnlyList" => (WireKind.List, item),
                "IReadOnlyCollection" or "IEnumerable" or "ICollection" or "IList" or "List" or "HashSet"
                    or "ImmutableArray" or "ImmutableList" or "ImmutableHashSet" => (WireKind.Collection, item),
                _ => null,
            },
        _ => null,
    };
}
