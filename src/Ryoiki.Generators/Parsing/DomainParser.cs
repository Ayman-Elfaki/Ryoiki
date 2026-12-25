using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

internal static class DomainParser
{
    /// <summary>How deep entities may contain entities. Also stops an entity that contains itself.</summary>
    private const int MaxDepth = 4;

    public static ValueModel? Value(INamedTypeSymbol type, AttributeData attribute)
    {
        if (attribute.AttributeClass?.TypeArguments.FirstOrDefault() is not { } primitive)
        {
            return null;
        }

        var isNumber = primitive.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_Double;
        var minLength = attribute.NamedArguments.Any(argument => argument.Key == "MinLength")
            ? attribute.Named<int>("MinLength")
            : 1;
        return new ValueModel(
            type.Declaration(),
            primitive.FullName(),
            primitive.SpecialType == SpecialType.System_String,
            isNumber,
            isNumber || primitive.Name is "DateOnly" or "DateTimeOffset" or "TimeOnly" or "TimeSpan" or "DateTime",
            minLength,
            attribute.Named<int>("MaxLength"),
            attribute.Named<string>("Pattern"),
            Bound("Min", double.NegativeInfinity),
            Bound("Max", double.PositiveInfinity));

        string Bound(string name, double fallback)
        {
            var bound = attribute.NamedArguments.Any(argument => argument.Key == name) ? attribute.Named<double>(name) : fallback;
            var text = bound.ToString("R", CultureInfo.InvariantCulture);
            if (primitive.SpecialType is not (SpecialType.System_Double or SpecialType.System_Single))
            {
                // A cast would round it to 15 digits. One beyond what a decimal can hold limits nothing: the analyzer refuses the other direction.
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
                    ? exact.ToString(CultureInfo.InvariantCulture) + "m"
                    : "null";
            }

            var literal = double.IsNegativeInfinity(bound) ? "double.NegativeInfinity"
                : double.IsPositiveInfinity(bound) ? "double.PositiveInfinity"
                : double.IsNaN(bound) ? "double.NaN"
                : text + "d";
            return primitive.SpecialType == SpecialType.System_Single ? $"(float){literal}" : literal;
        }
    }

    public static EventModel? Event(INamedTypeSymbol type, AttributeData attribute) =>
        attribute.ConstructorArguments.FirstOrDefault().Value is string name
            ? new EventModel(type.Declaration(), name, Version(attribute), EventKey(type, attribute)?.Name.Escaped(), EventKey(type, attribute)?.Type.Name ?? "")
            : null;

    /// <summary>The property that an event is about, unless it has none or one that cannot be used.</summary>
    public static IPropertySymbol? EventKey(INamedTypeSymbol type, AttributeData attribute) =>
        attribute.Named<string>("Key") is { } key
            ? type.PublicProperties().FirstOrDefault(property => property.Name == key && IsKey(property.Type))
            : null;

    public const string KeyTypes = "It must be an ID, a string, a Guid, a whole number, an enum or a [Value] of one of these, and never null, so that the same key is always written the same way";

    /// <summary>Whether equal values are always written the same way, which is not so for decimals or times.</summary>
    public static bool IsKey(ITypeSymbol type) => type.NullableAnnotation != NullableAnnotation.Annotated && type switch
    {
        { TypeKind: TypeKind.Enum } => true,
        { SpecialType: SpecialType.System_String or (>= SpecialType.System_SByte and <= SpecialType.System_UInt64) } => true,
        _ => type.Has("IdAttribute") || type.FullName() == "global::System.Guid"
            || (type.Attribute("ValueAttribute`1") is { AttributeClass.TypeArguments: [var primitive] } && IsKey(primitive)),
    };

    /// <summary>The properties of a message with <c>[Traced]</c>. On a record it is often written on a parameter, also in a compiled assembly.</summary>
    public static IEnumerable<IPropertySymbol> TracedProperties(ITypeSymbol message) => Marked(message, "TracedAttribute");

    /// <summary>The public properties with an attribute, whether it is written on the property or on the parameter that makes it.</summary>
    public static IEnumerable<IPropertySymbol> Marked(ITypeSymbol owner, string attribute) => owner.PublicProperties().Where(property =>
        property.Has(attribute) || (owner is INamedTypeSymbol type && type.InstanceConstructors.Any(constructor => constructor.Parameters.Any(parameter =>
            parameter.Name == property.Name && parameter.Has(attribute) && SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type)))));

    public static IEnumerable<TracedModel> Traced(ITypeSymbol? message) => message is null ? [] : TracedProperties(message)
        .Where(property => IsTraceable(property.Type)).Select(property => new TracedModel(property.Name.Escaped(), SnakeCase(property.Name)));

    /// <summary>Whether a value of the type is a short text.</summary>
    public static bool IsTraceable(ITypeSymbol type) => type.Unwrap().Type is var plain
        && (IsPrimitive(plain) || plain.TypeKind == TypeKind.Enum || plain.SpecialType == SpecialType.System_Decimal
            || plain.Has("IdAttribute") || plain.Has("ValueAttribute`1"));

    private static string SnakeCase(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))
            ? "_" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));

    public static int Version(AttributeData attribute) =>
        attribute.NamedArguments.Any(argument => argument.Key == "Version") ? attribute.Named<int>("Version") : 1;

    /// <summary>The state a specification is about, read from the signature of its <c>Criteria</c> method.</summary>
    public static ITypeSymbol? Target(INamedTypeSymbol specification) =>
        specification.GetMembers("Criteria").OfType<IMethodSymbol>().FirstOrDefault(method => method.Parameters.IsEmpty)
            ?.ReturnType is INamedTypeSymbol { Name: "Expression", TypeArguments: [INamedTypeSymbol { Name: "Func", TypeArguments: [var state, _] }] }
            ? state
            : null;

    public static bool IsStamped(INamedTypeSymbol aggregate) => aggregate.Attribute("AggregateAttribute")?.Named<bool>("Stamped") == true;

    public static AggregateModel? Aggregate(INamedTypeSymbol type)
    {
        if (type.IdType() is not { } id)
        {
            return null;
        }

        var isWorkflow = type.Has("WorkflowAttribute");
        var states = type.States().ToList();
        var lifecycle = isWorkflow ? new Lifecycle(type, states) : null;
        return new AggregateModel(
            type.Declaration(),
            id.FullName(),
            states.Select(state => new StateModel(
                state.Name, state.FullName(), state.PrimaryParameters().Select(parameter => Property(parameter)).ToEquatable(),
                lifecycle?.ReachableFrom(state).Select(later => later.Name).OrderBy(name => name, StringComparer.Ordinal).ToEquatable() ?? default)).ToEquatable(),
            isWorkflow,
            IsStamped(type),
            (isWorkflow ? WorkflowParser.Handlers(type, id, null) : []).ToEquatable(),
            (isWorkflow && HandlerParser.FailureRules(type, null) is { } rules ? rules : []).ToEquatable(),
            (isWorkflow && HandlerParser.Behaviors(type, null) is { } behaviors ? behaviors : []).ToEquatable(),
            WorkflowParser.HasHistory(type),
            isWorkflow ? WorkflowParser.Retention(type, null) : null);
    }

    /// <param name="isMember">Whether it is in a record with columns of its own, where only single values can be.</param>
    public static PropertyModel Property(IParameterSymbol parameter, int depth = 0, bool isMember = false)
    {
        var (type, nullable) = parameter.Type.Unwrap();
        var model = new PropertyModel(parameter.Name, type.FullName(), nullable, type.IsValueType, PropertyKind.Json);

        if (type.Has("IdAttribute"))
        {
            return model with { Kind = PropertyKind.Id };
        }

        if (type.Attribute("ValueAttribute`1") is { AttributeClass.TypeArguments: [var primitive] } value)
        {
            return model with
            {
                Kind = PropertyKind.Value,
                Primitive = primitive.FullName(),
                MaxLength = value.Named<int>("MaxLength"),
            };
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return model with { Kind = PropertyKind.Enum };
        }

        if (IsPrimitive(type))
        {
            return model with { Kind = PropertyKind.Primitive };
        }

        if (isMember)
        {
            return model;
        }

        if (type is INamedTypeSymbol record && record.Has("ColumnsAttribute"))
        {
            return model with
            {
                Kind = PropertyKind.Columns,
                Members = record.PrimaryParameters().Select(member => Property(member, isMember: true)).ToEquatable(),
            };
        }

        if (depth < MaxDepth
            && type is INamedTypeSymbol { TypeArguments: [INamedTypeSymbol item] } list && item.Has("EntityAttribute")
            && item.IdType() is { } itemId && (list.IsRyoiki("EntityList`1") || list.IsRyoiki("NonEmpty`1")))
        {
            return model with
            {
                Kind = list.Name == "EntityList" ? PropertyKind.Entities : PropertyKind.NonEmptyEntities,
                Entity = new EntityModel(
                    item.Name, item.FullName(), itemId.FullName(),
                    item.PrimaryParameters().Select(child => Property(child, depth + 1)).ToEquatable()),
            };
        }

        return model;
    }

    /// <summary>Types that databases and query strings understand as they are.</summary>
    public static bool IsPrimitive(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_Boolean or SpecialType.System_String or SpecialType.System_DateTime
            or (>= SpecialType.System_SByte and <= SpecialType.System_Double)
        || (type is { IsValueType: true, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            && type.Name is "Guid" or "DateTimeOffset" or "DateOnly" or "TimeOnly" or "TimeSpan");
}

internal static class WorkflowParser
{
    /// <summary>Reads the <c>[On]</c> methods of a workflow, reporting the ones that cannot work.</summary>
    public static IEnumerable<WorkflowHandler> Handlers(
        INamedTypeSymbol workflow, INamedTypeSymbol id, Action<ISymbol, string>? report)
    {
        var handlers = new List<WorkflowHandler>();
        foreach (var type in workflow.States().Prepend(workflow))
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.Attribute("OnAttribute") is not { } on || Handler(workflow, type, method, on, id, report) is not { } handler)
                {
                    continue;
                }

                if (Clash(handlers, handler) is { } problem)
                {
                    report?.Invoke(method, $"{workflow.Name}.{method.Name} {problem}");
                    continue;
                }

                handlers.Add(handler);
            }
        }

        if (report is not null && workflow.Attribute("WorkflowAttribute")?.Named<string>("KeepEnded") is not null)
        {
            // Those that start a workflow find none anyway.
            foreach (var group in handlers.Where(handler => handler.Event is not null).GroupBy(handler => handler.Event)
                .Where(group => group.All(handler => handler.State is not null && handler.IgnoresMissing is null)))
            {
                var first = group.First();
                var state = workflow.States().First(state => state.Name == first.State);
                report(state.GetMembers(first.Method).First(), $"{workflow.Name}.{first.Method} has to say what happens IfMissing, because the workflow is deleted some time after it has ended and the event can still arrive then. Use Otherwise.Ignore, or Otherwise.Fail if the event may also come before the workflow starts");
            }
        }

        return handlers;
    }

    public static bool HasHistory(INamedTypeSymbol type) => type.Attribute("WorkflowAttribute")?.Named<bool>("History") == true;

    /// <summary>When a workflow is deleted, or null if it is not.</summary>
    public static RetentionModel? Retention(INamedTypeSymbol workflow, Action<ISymbol, string>? report)
    {
        if (workflow.Attribute("WorkflowAttribute")?.Named<string>("KeepEnded") is not { } keep)
        {
            return null;
        }

        if (!Duration.TryParse(keep, out var time))
        {
            report?.Invoke(workflow, $"{workflow.Name} has an invalid KeepEnded '{keep}'. {Duration.Format}");
            return null;
        }

        var states = workflow.States().ToList();
        var lifecycle = new Lifecycle(workflow, states);
        var ended = states.Where(lifecycle.IsEnd).Select(state => state.Name).ToEquatable();
        if (ended.Count == 0)
        {
            report?.Invoke(workflow, $"{workflow.Name} sets KeepEnded, but never ends, because there is something to do in each of its states. Add a state without any methods that return a Decision, or remove KeepEnded");
            return null;
        }

        return new RetentionModel(time.Ticks, ended);
    }

    /// <summary>What the behaviors around a workflow get to see: every event, and the arguments of its timeouts.</summary>
    public static IEnumerable<Wrapped> Wrapped(INamedTypeSymbol workflow, Compilation compilation)
    {
        var methods = workflow.States().Prepend(workflow).SelectMany(type => type.GetMembers().OfType<IMethodSymbol>())
            .Where(method => method.Has("OnAttribute")).ToList();
        var messages = methods.SelectMany(method => method.Parameters).Select(parameter => parameter.Type).Distinct<ITypeSymbol>(SymbolEqualityComparer.Default);
        return messages.Concat(methods.Any(method => method.Parameters.IsEmpty) && compilation.GetTypeByMetadataName("Ryoiki.TimeoutArgs") is { } timeout ? [timeout] : [])
            .Select(message => new Wrapped(workflow, message, null));
    }

    /// <summary>Of two handlers for an event in one state only one could be called, and its workflow is found before its state is known.</summary>
    private static string? Clash(List<WorkflowHandler> handlers, WorkflowHandler added)
    {
        var others = handlers.Where(handler => handler.Event is not null && handler.Event == added.Event).ToList();
        return others.FirstOrDefault(handler => handler.State == added.State) is { } same
                ? $"handles the same event as {same.Method}{(added.State is null ? ", which already starts the workflow" : " in the same state")}. Combine them"
            : others.FirstOrDefault(handler => handler.Key != added.Key) is { } other
                ? $"finds the workflow by {added.Key}, but {other.Method} finds it by {other.Key} for the same event. Use one Key"
            : (added.IgnoresMissing ?? added.IgnoresLate) is not null && others.FirstOrDefault(handler => handler.State is null) is { } start
                ? $"says what happens to an event that is missing its workflow or late, but {start.Method} starts the workflow with the same event, so it never is. Remove IfMissing and IfLate"
            : others.FirstOrDefault(handler => Differ(handler.IgnoresMissing, added.IgnoresMissing) || Differ(handler.IgnoresLate, added.IgnoresLate)) is { } contrary
                ? $"and {contrary.State}.{contrary.Method} disagree about what happens to the same event. IfMissing and IfLate go for the event in all states, so say it once"
            : null;

        static bool Differ(bool? one, bool? two) => one is not null && two is not null && one != two;
    }

    /// <summary>What is said about an event that cannot be handled. Null if nothing is.</summary>
    private static bool? Ignores(AttributeData on, string name) =>
        on.NamedArguments.Where(argument => argument.Key == name).Select(argument => (bool?)(argument.Value.Value is 1)).FirstOrDefault();

    private static WorkflowHandler? Handler(
        INamedTypeSymbol workflow, INamedTypeSymbol type, IMethodSymbol method, AttributeData on, INamedTypeSymbol id,
        Action<ISymbol, string>? report)
    {
        var isStart = SymbolEqualityComparer.Default.Equals(type, workflow);
        if (method.DeclaredAccessibility == Accessibility.Private)
        {
            return Fail("must not be private");
        }

        if (isStart != method.IsStatic)
        {
            return Fail(isStart ? "must be static to start the workflow, or move to a state" : "must be an instance method of its state");
        }

        if (method.ReturnType is not INamedTypeSymbol { TypeArguments: [var next] } decision || !decision.IsRyoiki("Decision`1")
            || !SymbolEqualityComparer.Default.Equals(next.AggregateOf(), workflow))
        {
            return Fail($"must return a Decision about {workflow.Name}");
        }

        if (on.Named<bool>("EveryHost"))
        {
            return Fail("cannot run on every host, because there is only one instance of the workflow. EveryHost is for event handlers of their own");
        }

        var (ignoresMissing, ignoresLate) = (Ignores(on, "IfMissing"), Ignores(on, "IfLate"));
        if (isStart && (ignoresMissing ?? ignoresLate) is not null)
        {
            return Fail("starts the workflow, so its event is never without one or late. Remove IfMissing and IfLate");
        }

        var (after, at) = (on.Named<string>("After"), on.Named<string>("At"));
        if (after is not null && at is not null)
        {
            return Fail("sets both After and At");
        }

        if ((after ?? at) is not null)
        {
            var timer = after is not null ? "After" : "At";
            return isStart ? Fail($"cannot use {timer}, because there is no state to wait in")
                : (ignoresMissing ?? ignoresLate) is not null ? Fail($"cannot use IfMissing or IfLate with {timer}. A timeout that comes too late does nothing anyway")
                : !method.Parameters.IsEmpty ? Fail($"must not have parameters when it uses {timer}")
                : at is not null
                    ? type.PublicProperties().Any(property => property.Name == at && IsTime(property.Type))
                        ? new WorkflowHandler(method.Name, type.Name, type.FullName(), null, "", 0, null, 0, at)
                        : Fail($"runs at '{at}', which is not a public DateTimeOffset property of {type.Name}")
                : Duration.TryParse(after!, out var delay)
                    ? new WorkflowHandler(method.Name, type.Name, type.FullName(), null, "", 0, null, delay.Ticks)
                    : Fail($"has an invalid duration '{after}'. {Duration.Format}");
        }

        if (method.Parameters is not [{ Type: INamedTypeSymbol @event }] || @event.Attribute("EventAttribute") is not { } data)
        {
            return Fail("must take exactly one [Event]");
        }

        var key = on.Named<string>("Key");
        var keys = @event.PublicProperties()
            .Where(property => SymbolEqualityComparer.Default.Equals(property.Type, id) && (key is null || property.Name == key))
            .ToList();
        return keys is [var single]
            ? new WorkflowHandler(
                method.Name, isStart ? null : type.Name, isStart ? null : type.FullName(), @event.FullName(),
                data.ConstructorArguments[0].Value as string ?? "", DomainParser.Version(data), single.Name, 0,
                Traced: DomainParser.Traced(@event).ToEquatable(), IgnoresMissing: ignoresMissing, IgnoresLate: ignoresLate)
            : Fail(keys.Count == 0
                ? $"handles {@event.Name}, which has no {(key is null ? "" : key + " ")}property of type {id.Name} to find the workflow by"
                : $"handles {@event.Name}, which has several {id.Name} properties; choose one with Key");

        static bool IsTime(ITypeSymbol type) =>
            (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var value] } ? value : type)
            is { Name: "DateTimeOffset", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

        WorkflowHandler? Fail(string problem)
        {
            report?.Invoke(method, $"{workflow.Name}.{method.Name} {problem}");
            return null;
        }
    }
}
