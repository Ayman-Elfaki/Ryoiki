using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Ryoiki.Generators.Emitting;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Parsing;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Analyzers;

/// <summary>RYK003, RYK004, RYK005 and RYK008: the shape of aggregates, workflows and entities.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DomainAnalyzer : DiagnosticAnalyzer
{
    private static readonly string[] RoleAttributes =
        ["EntityAttribute", "ValueAttribute`1", "IdAttribute", "EventAttribute", "SpecificationAttribute"];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Rules.Shape, Rules.Mutable, Rules.Transitions, Rules.Storage, Rules.Value];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
    }

    private static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.IsAggregate())
        {
            Aggregate(context, type);
        }
        else if (type.Has("EntityAttribute"))
        {
            if (type.IdType() is null || !type.IsRecord || !type.IsSealed)
            {
                Report(context, Rules.Shape, type, $"The entity {type.Name} must be a sealed record whose first parameter is an [Id] named Id");
            }

            Immutable(context, type);
        }
        else if (type.Has("EventAttribute") || type.Has("ValueAttribute`1"))
        {
            Immutable(context, type);
        }

        if (type.Attribute("ValueAttribute`1") is { } value && ValueProblem(value) is { } problem)
        {
            Report(context, Rules.Value, type, $"{type.Name} {problem}");
        }

        if (type.Has("EntityAttribute") || type.Has("ValueAttribute`1"))
        {
            Unsaved(context, type, type.SetApart());
        }

        if (type.Has("EventAttribute"))
        {
            Serialized(context, type);
        }
        else if (type.Name == "Args" && type.ContainingType?.Has("JobAttribute") == true)
        {
            Serialized(context, type);
        }

        if (type.BaseType is { } parent && parent.IsAggregate() && !SymbolEqualityComparer.Default.Equals(type.ContainingType, parent))
        {
            Report(context, Rules.Shape, type, $"{type.Name} is a state of {parent.Name}, so it must be nested in it");
        }
    }

    private static string? ValueProblem(AttributeData attribute)
    {
        if (attribute.AttributeClass?.TypeArguments is not [var primitive] || primitive.TypeKind == TypeKind.Error)
        {
            return null;
        }

        if (!DomainParser.IsPrimitive(primitive) && primitive.SpecialType != SpecialType.System_Char)
        {
            return $"wraps {primitive.Name}, which is not a primitive. Use a record for anything made of parts";
        }

        var isText = primitive.SpecialType == SpecialType.System_String;
        var isNumber = primitive.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_Double;
        foreach (var name in attribute.NamedArguments.Select(argument => argument.Key))
        {
            if (name is "MinLength" or "MaxLength" or "Pattern" ? !isText : !isNumber)
            {
                return $"sets {name}, which means nothing for {primitive.Name}. Implement Check instead";
            }
        }

        var (shortest, longest) = (Named("MinLength", 1), Named("MaxLength", 0));
        if (shortest < 0 || longest < 0 || (longest > 0 && shortest > longest))
        {
            return "has lengths that no text can satisfy";
        }

        if (double.IsNaN(Named("Min", 0d)) || double.IsNaN(Named("Max", 0d)))
        {
            return "has a bound that is not a number";
        }

        if (Named("Min", double.NegativeInfinity) > Named("Max", double.PositiveInfinity))
        {
            return "has a Min above its Max";
        }

        if (isNumber && Range(primitive.SpecialType) is var (least, most)
            && (Named("Min", double.NegativeInfinity) > most || Named("Max", double.PositiveInfinity) < least))
        {
            return $"has a bound that no {primitive.Name} can meet";
        }

        try
        {
            _ = new Regex(attribute.Named<string>("Pattern") ?? "");
            return null;
        }
        catch (ArgumentException exception)
        {
            return $"has an invalid Pattern: {exception.Message}";
        }

        T Named<T>(string name, T fallback) =>
            attribute.NamedArguments.FirstOrDefault(argument => argument.Key == name).Value.Value is T given ? given : fallback;
    }

    private static (double Least, double Most) Range(SpecialType number) => number switch
    {
        SpecialType.System_SByte => (sbyte.MinValue, sbyte.MaxValue),
        SpecialType.System_Byte => (byte.MinValue, byte.MaxValue),
        SpecialType.System_Int16 => (short.MinValue, short.MaxValue),
        SpecialType.System_UInt16 => (ushort.MinValue, ushort.MaxValue),
        SpecialType.System_Int32 => (int.MinValue, int.MaxValue),
        SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue),
        SpecialType.System_Int64 => (long.MinValue, long.MaxValue),
        SpecialType.System_UInt64 => (ulong.MinValue, ulong.MaxValue),
        SpecialType.System_Single => (float.MinValue, float.MaxValue),
        SpecialType.System_Double => (double.MinValue, double.MaxValue),

        // The nearest double is already more than a decimal can hold, so this is the one before it.
        _ => (-79228162514264328000000000000d, 79228162514264328000000000000d),
    };

    private static void Aggregate(SymbolAnalysisContext context, INamedTypeSymbol type)
    {
        if (!type.IsRecord || !HasModifier(type, "closed"))
        {
            Report(context, Rules.Shape, type, $"{type.Name} must be a closed partial record, so its states are a complete, known set");
        }

        if (type.IdType() is null)
        {
            Report(context, Rules.Shape, type, $"The first parameter of {type.Name} must be an [Id] named Id");
        }

        var states = type.States().ToList();
        if (states.Count == 0)
        {
            Report(context, Rules.Shape, type, $"{type.Name} has no states. Nest at least one sealed record deriving from it");
        }

        foreach (var saved in states.Prepend(type))
        {
            Unsaved(context, saved, saved.SetApart().Where(property => SymbolEqualityComparer.Default.Equals(property.ContainingType, saved)));
        }

        foreach (var nested in type.GetTypeMembers().Where(nested => nested.IsRecord && !RoleAttributes.Any(nested.Has)))
        {
            if (!SymbolEqualityComparer.Default.Equals(nested.BaseType, type))
            {
                Report(context, Rules.Shape, nested, $"{type.Name}.{nested.Name} is nested in an aggregate, so it must derive from {type.Name}(Id)");
            }
            else if (!nested.IsSealed)
            {
                Report(context, Rules.Shape, nested, $"The state {type.Name}.{nested.Name} must be sealed");
            }
            else if (nested.IdType() is null || !PassesId(nested))
            {
                Report(context, Rules.Shape, nested, $"The state {type.Name}.{nested.Name} must take Id first and pass it on unchanged: {type.Name}(Id)");
            }

            Immutable(context, nested);
        }

        Transitions(context, type, states);
        Storage(context, type, states);
    }

    /// <summary>Rows hold the parameters and nothing else. A property without a field of its own only shows what is there.</summary>
    private static void Unsaved(SymbolAnalysisContext context, INamedTypeSymbol type, IEnumerable<IPropertySymbol> extra)
    {
        foreach (var property in extra.Where(property => property.SetMethod!.IsInitOnly && property.HasStorage()))
        {
            Report(context, Rules.Storage, property, $"{type.Name}.{property.Name} would not be saved, because it is not {(type.Has("ValueAttribute`1") ? "part of the value. Use a record for anything made of parts" : $"a parameter of {type.Name}. Make it one, or compute it from them")}");
        }
    }

    private static void Transitions(SymbolAnalysisContext context, INamedTypeSymbol aggregate, List<INamedTypeSymbol> states)
    {
        foreach (var type in states.Prepend(aggregate))
        {
            foreach (var method in Lifecycle.Methods(type))
            {
                if (method.ReturnType.UnwrapTask().Type is { } returned && returned.AggregateOf() is not null)
                {
                    Report(context, Rules.Transitions, method, $"{type.Name}.{method.Name} returns a bare state. Return Decision<{returned.Name}> so its events are kept, or make it private");
                }
                else if (Lifecycle.Decided(method) is { } state)
                {
                    if (!SymbolEqualityComparer.Default.Equals(state.Subject().AggregateOf(), aggregate))
                    {
                        Report(context, Rules.Transitions, method, $"{type.Name}.{method.Name} decides about {state.Subject().Name}, which does not belong to {aggregate.Name}");
                    }
                    else if (state.IsRyoiki("Removed`1") && aggregate.Has("WorkflowAttribute"))
                    {
                        Report(context, Rules.Transitions, method, $"{type.Name}.{method.Name} removes the workflow. The next event for it would start another one, so end in a state that handles nothing");
                    }
                }
            }
        }

        var reached = new Lifecycle(aggregate, states).ReachableFrom(aggregate);
        if (reached.Count == 0 && states.Count > 0)
        {
            Report(context, Rules.Transitions, aggregate, $"{aggregate.Name} cannot be created. Add a static method returning a Decision about its first state");
            return;
        }

        foreach (var state in states.Where(state => !reached.Contains(state)))
        {
            Report(context, Rules.Transitions, state, $"Nothing leads to {aggregate.Name}.{state.Name}. Add a transition or remove the state");
        }
    }

    /// <summary>What the rows of an aggregate and of an entity have besides their <c>Id</c>.</summary>
    private static readonly string[] StateColumns = ["State", "Version", "StateVersion"], EntityColumns = ["ParentId", "Position"],
        StampedColumns = [.. StateColumns, "CreatedAt", "UpdatedAt"], EndingColumns = [.. StateColumns, "EndedAt"];

    private static void Storage(SymbolAnalysisContext context, INamedTypeSymbol aggregate, List<INamedTypeSymbol> states)
    {
        var reserved = DomainParser.IsStamped(aggregate) ? StampedColumns
            : aggregate.Has("WorkflowAttribute") && WorkflowParser.Retention(aggregate, null) is not null ? EndingColumns : StateColumns;
        var columns = new Dictionary<string, PropertyModel>();
        var names = new Dictionary<string, string>();
        foreach (var parameter in states.SelectMany(state => state.PrimaryParameters()).Where(parameter => parameter.Name != "Id"))
        {
            if (parameter.Type is INamedTypeSymbol { TypeArguments: [INamedTypeSymbol item] } && item.Has("EntityAttribute") && item.IdType() is null)
            {
                continue; // RYK003 already reports the entity.
            }

            var property = DomainParser.Property(parameter);
            if (columns.TryGetValue(property.Name, out var column) && column.Storage != property.Storage)
            {
                Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{property.Name} has a different type than the same property in another state of {aggregate.Name}. Use one type, or another name");
            }

            if (!property.IsCollection)
            {
                Column(context, parameter, names, reserved);
            }

            columns[property.Name] = property;
            Stored(context, parameter, reserved, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
        }
    }

    private static void Stored(SymbolAnalysisContext context, IParameterSymbol parameter, string[] reserved, HashSet<ITypeSymbol> visited)
    {
        var (type, _) = parameter.Type.Unwrap();
        if (reserved.Contains(parameter.Name))
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} collides with a column that the row has anyway. Choose another name");
        }
        else if (parameter.Name.IsKeyword())
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} is named like a keyword of C#, which generated code cannot use. Choose another name");
        }
        else if (type.AggregateOf() is { } other)
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} holds another aggregate. Refer to {other.Name} by its ID");
        }
        else if (type.Has("EntityAttribute"))
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} is a single entity. Keep entities in an EntityList or NonEmpty, or make {type.Name} a plain record");
        }
        else if (type is INamedTypeSymbol { TypeArguments: [INamedTypeSymbol item] } list && item.Has("EntityAttribute"))
        {
            if (!list.IsRyoiki("EntityList`1") && !list.IsRyoiki("NonEmpty`1"))
            {
                Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} must be an EntityList<{item.Name}> or NonEmpty<{item.Name}>");
            }
            else if (!visited.Add(item))
            {
                Report(context, Rules.Storage, parameter, $"{item.Name} contains itself, which cannot be stored");
            }
            else
            {
                var names = new Dictionary<string, string>();
                foreach (var child in item.PrimaryParameters().Where(child => child.Name != "Id"))
                {
                    if (!(child.Type is INamedTypeSymbol { TypeArguments: [var inner] } && inner.Has("EntityAttribute")))
                    {
                        Column(context, child, names, EntityColumns);
                    }

                    Stored(context, child, EntityColumns, visited);
                }

                visited.Remove(item);
            }
        }
        else if (DomainParser.Property(parameter) is var property
            && (property.Kind == PropertyKind.Json ? JsonShape.Problem(type) : property.Kind == PropertyKind.Columns ? Uncolumned((INamedTypeSymbol)type, property) : null) is { } problem)
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{parameter.Name} {problem}");
        }
    }

    /// <summary>Why a record cannot be stored in columns of its own.</summary>
    private static string? Uncolumned(INamedTypeSymbol record, PropertyModel property) =>
        !record.IsRecord || record.IsAbstract || property.Members.Count == 0 ? $"is a {record.Name}, whose [Columns] is for records that are created from their parameters"
        : record.BaseType is { SpecialType: not SpecialType.System_Object } parent ? $"is a {record.Name} with [Columns], which cannot derive from another record such as {parent.Name}"
        : property.Members.FirstOrDefault(member => member.Kind == PropertyKind.Json) is { } complex
            ? $"is a {record.Name} with [Columns], but its {complex.Name} is more than a single value. Such a record can hold IDs, values, enums and simple types. Flatten it, or leave out [Columns] to store it as JSON"
        : property.Members.FirstOrDefault(member => member.Name.IsKeyword()) is { } keyword
            ? $"is a {record.Name} with [Columns], whose {keyword.Name} is named like a keyword of C#, which generated code cannot use. Choose another name"
        : record.SetApart().FirstOrDefault() is { } extra
            ? $"is a {record.Name} with [Columns], whose {extra.Name} would not be saved, because it is not a parameter of {record.Name}. Make it one, or compute it from them"
        : property.Members.All(member => member.Nullable)
            ? $"is a {record.Name} with [Columns], of which everything may be null. Then one that is empty looks like one that is missing. Make one of its parameters required"
        : null;

    /// <summary>Columns are named in snake_case, where <c>UserID</c> and <c>UserId</c> are the same.</summary>
    private static void Column(SymbolAnalysisContext context, IParameterSymbol parameter, Dictionary<string, string> names, string[] reserved)
    {
        if (reserved.Contains(parameter.Name))
        {
            return; // Reported by its name.
        }

        var name = PersistenceEmitter.SnakeCase(parameter.Name);
        if (DomainParser.Property(parameter) is not { Kind: PropertyKind.Columns } property)
        {
            Column(context, parameter, name, parameter.Name, names, reserved);
            return;
        }

        foreach (var member in property.Members)
        {
            Column(context, parameter, $"{name}_{PersistenceEmitter.SnakeCase(member.Name)}", $"{parameter.Name}.{member.Name}", names, reserved);
        }
    }

    private static void Column(
        SymbolAnalysisContext context, IParameterSymbol parameter, string name, string path, Dictionary<string, string> names, string[] reserved)
    {
        if (reserved.Prepend("Id").FirstOrDefault(column => PersistenceEmitter.SnakeCase(column) == name) is { } taken)
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{path} would be stored in the column {name}, which every row has for its {taken}. Choose another name");
        }
        else if (names.TryGetValue(name, out var other) && other != path)
        {
            Report(context, Rules.Storage, parameter, $"{parameter.ContainingType.Name}.{path} would be stored in the column {name}, which {other} also needs. Choose another name");
        }
        else
        {
            names[name] = path;
        }
    }

    /// <summary>Events and job arguments travel as JSON.</summary>
    private static void Serialized(SymbolAnalysisContext context, INamedTypeSymbol type)
    {
        if (JsonShape.Loss(type) is { } loss)
        {
            Report(context, Rules.Storage, type, $"{type.Name} {loss}");
        }

        foreach (var property in type.PublicProperties().Where(property => !property.IsImplicitlyDeclared || type.IsRecord))
        {
            if (JsonShape.Problem(property.Type.Unwrap().Type) is { } problem)
            {
                Report(context, Rules.Storage, property, $"{type.Name}.{property.Name} {problem}");
            }
        }
    }

    private static void Immutable(SymbolAnalysisContext context, INamedTypeSymbol type) =>
        Immutable(type, type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default),
            (symbol, message) => Report(context, Rules.Mutable, symbol, message));

    private static void Immutable(INamedTypeSymbol type, ISymbol origin, HashSet<ITypeSymbol> visited, Action<ISymbol, string> report)
    {
        if (!visited.Add(type))
        {
            return;
        }

        foreach (var member in type.GetMembers().Where(member => member is { IsStatic: false, IsImplicitlyDeclared: false }))
        {
            var place = SymbolEqualityComparer.Default.Equals(type, origin) ? member : origin;
            if (member is IFieldSymbol { IsReadOnly: false, IsConst: false, AssociatedSymbol: null })
            {
                report(place, $"{type.Name}.{member.Name} is a mutable field");
            }

            if (member is not IPropertySymbol property)
            {
                continue;
            }

            if (property.SetMethod is { IsInitOnly: false })
            {
                report(place, $"{type.Name}.{property.Name} has a setter. Make it a parameter of its record, and return a new instance to change it");
            }

            var (propertyType, _) = property.Type.Unwrap();
            if (JsonShape.IsMutable(propertyType))
            {
                report(place, $"{type.Name}.{property.Name} is a mutable {propertyType.Name}. Use EntityList, NonEmpty or an immutable collection");
            }
            else
            {
                Contents(propertyType, place, visited, report);
            }
        }
    }

    /// <summary>Looks into records of this project, and into what generic types such as collections hold.</summary>
    private static void Contents(ITypeSymbol type, ISymbol place, HashSet<ITypeSymbol> visited, Action<ISymbol, string> report)
    {
        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        if (named.IsRecord && named.DeclaringSyntaxReferences.Any())
        {
            Immutable(named, place, visited, report);
        }

        foreach (var argument in named.TypeArguments)
        {
            if (JsonShape.IsMutable(argument))
            {
                report(place, $"{type.Name} holds a mutable {argument.Name}. Use an immutable collection");
            }
            else
            {
                Contents(argument, place, visited, report);
            }
        }
    }

    private static bool PassesId(INamedTypeSymbol state) => state.DeclaringSyntaxReferences
        .Select(reference => reference.GetSyntax()).OfType<RecordDeclarationSyntax>()
        .SelectMany(record => record.BaseList?.Types ?? default)
        .OfType<PrimaryConstructorBaseTypeSyntax>()
        .Any(parent => parent.ArgumentList.Arguments is [{ Expression: IdentifierNameSyntax { Identifier.ValueText: "Id" } }, ..]);

    private static bool HasModifier(INamedTypeSymbol type, string modifier) => type.DeclaringSyntaxReferences
        .Select(reference => reference.GetSyntax()).OfType<TypeDeclarationSyntax>()
        .Any(declaration => declaration.Modifiers.Any(token => token.ValueText == modifier));

    private static void Report(SymbolAnalysisContext context, DiagnosticDescriptor rule, ISymbol symbol, string message) =>
        context.ReportDiagnostic(Diagnostic.Create(rule, symbol.Locations.FirstOrDefault(), message));
}
