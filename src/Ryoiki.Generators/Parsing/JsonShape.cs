using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>Finds types that would lose data as JSON, or could be written but never read again.</summary>
internal static class JsonShape
{
    private static readonly string[] Formats = ["JsonConverterAttribute", "JsonDerivedTypeAttribute", "JsonPolymorphicAttribute"];

    /// <summary>The end of a sentence that starts with the property's name, or null when the type is fine.</summary>
    public static string? Problem(ITypeSymbol type) => Problem(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    private static string? Problem(ITypeSymbol type, HashSet<ITypeSymbol> visited)
    {
        type = type.Unwrap().Type;
        if (type is IArrayTypeSymbol array)
        {
            return Problem(array.ElementType, visited);
        }

        if (!visited.Add(type) || type is not INamedTypeSymbol named || type.TypeKind is TypeKind.Error or TypeKind.Enum
            || type.Has("IdAttribute") || type.Has("ValueAttribute`1") || DomainParser.IsPrimitive(type))
        {
            return null;
        }

        var isKnown = IsBuiltIn(named) || type.IsRyoiki("EntityList`1") || type.IsRyoiki("NonEmpty`1");
        if (!isKnown)
        {
            if (Formats.Any(name => Json(type, name) is not null))
            {
                return null;
            }

            if (named.IsTupleType)
            {
                return "holds a tuple, whose values are lost in JSON. Use a record";
            }

            if (type.SpecialType == SpecialType.System_Object || type.TypeKind is TypeKind.Delegate or TypeKind.Dynamic)
            {
                return $"holds an {type.Name}, whose type is lost in JSON. Use a type of your own";
            }

            if (type.IsAbstract && !IsCollection(named))
            {
                return $"holds a {type.Name}, which could be any type deriving from it. JSON would lose which one. Use a sealed record, or list the types with [JsonDerivedType]";
            }

            if (type.Name.EndsWith("Stack", StringComparison.Ordinal) && IsFrameworkCollection(named))
            {
                return $"holds an {type.Name}, whose items JSON would restore in reverse order. Use an ImmutableArray";
            }

            if (!IsSequence(named) && Loss(named) is { } loss)
            {
                return $"holds a {type.Name}, which {loss}";
            }
        }

        return named.TypeArguments
            .Concat(isKnown || IsSequence(named) ? [] : Properties(named).Where(property => Json(property, "JsonConverterAttribute") is null).Select(property => property.Type))
            .Select(part => Problem(part, visited)).FirstOrDefault(problem => problem is not null);
    }

    /// <summary>
    /// What the serializer could not restore of a class or struct, as the end of a sentence that starts with its name. It
    /// picks the constructor marked with [JsonConstructor], else the one without parameters, else the only public one. For a
    /// struct it does not look for the only one.
    /// </summary>
    public static string? Loss(INamedTypeSymbol type)
    {
        var constructors = type.InstanceConstructors.Where(constructor =>
            !(type.IsRecord && constructor.Parameters is [{ } copied] && SymbolEqualityComparer.Default.Equals(copied.Type, type))).ToList();
        var open = constructors.Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public).ToList();
        var marked = constructors.FirstOrDefault(constructor => Json(constructor, "JsonConstructorAttribute") is not null);
        var chosen = marked ?? open.FirstOrDefault(constructor => constructor.Parameters.IsEmpty)
            ?? (open.Count == 1 && !type.IsValueType ? open[0] : null);
        if (chosen is null && !type.IsValueType)
        {
            return open.Count == 0
                ? "has no public constructor, so JSON could not create it again"
                : "has several public constructors, so JSON would not know how to create it again. Mark one with [JsonConstructor]";
        }

        var members = Parents(type).SelectMany(parent => parent.GetMembers()).Where(member => !member.IsStatic).ToList();
        var properties = Properties(type).ToList();
        if (members.OfType<IFieldSymbol>().FirstOrDefault(field => field is { DeclaredAccessibility: Accessibility.Public, IsConst: false }
            && Json(field, "JsonIncludeAttribute") is null && !IsIgnored(field)) is { } exposed)
        {
            return $"keeps {exposed.Name} in a public field, which JSON leaves out. Use a type that keeps it in a property";
        }

        var parameters = chosen?.Parameters.Select(parameter => parameter.Name).ToList() ?? [];
        if (chosen?.Parameters.FirstOrDefault(parameter => !members.Any(member => IsSource(member, parameter))) is { } unmatched)
        {
            return $"has a constructor with the parameter '{unmatched.Name}', but no public property of that name and type for JSON to fill it from";
        }

        // Without parameters nothing runs the code that would have set them. With a single constructor it runs again, but
        // that does not add what was added to a list later.
        var fixedLater = properties.FirstOrDefault(property => !IsSettable(property) && property.HasStorage()
            && !parameters.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
            && (property.SetMethod is not null || constructors.Count > 1 || (IsMutable(property.Type) && property.Type is not IArrayTypeSymbol) || (type.IsValueType && marked is null)));
        if (fixedLater is not null)
        {
            return $"has {fixedLater.Name}, which JSON writes but could not set again. Make it init, or a parameter of the constructor";
        }

        // Private fields of other assemblies are not visible, but nothing that can be set means that there are some.
        var isOpaque = type.DeclaringSyntaxReferences.IsEmpty
            ? properties.Count > 0 || !type.IsRecord
            : members.OfType<IFieldSymbol>().Any(field => field.AssociatedSymbol is null);
        return isOpaque && parameters.Count == 0 && !properties.Any(IsSettable)
            && !members.Any(member => Json(member, "JsonIncludeAttribute") is not null)
                ? "has nothing that JSON could set, so it would come back empty. Use a record of its parts"
                : null;
    }

    /// <summary>The serializer ignores the case of the name, but not the least difference between the types.</summary>
    private static bool IsSource(ISymbol member, IParameterSymbol parameter) =>
        string.Equals(member.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
        && (member.DeclaredAccessibility == Accessibility.Public || Json(member, "JsonIncludeAttribute") is not null)
        && SymbolEqualityComparer.Default.Equals((member as IPropertySymbol)?.Type ?? (member as IFieldSymbol)?.Type, parameter.Type);

    /// <summary>Whether items can be added or replaced after it was created.</summary>
    public static bool IsMutable(ITypeSymbol type) =>
        type is IArrayTypeSymbol
        || (type.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
            && !type.Name.StartsWith("IReadOnly", StringComparison.Ordinal) && type.Name is not ("IEnumerable" or "KeyValuePair"))
        || type.ContainingNamespace?.ToDisplayString() is "System.Collections.Concurrent" or "System.Collections.ObjectModel";

    private static bool IsSettable(IPropertySymbol property) => property.SetMethod is { } set
        && (set.DeclaredAccessibility == Accessibility.Public || Json(property, "JsonIncludeAttribute") is not null);

    private static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol type) =>
        Parents(type).SelectMany(parent => parent.PublicProperties()).Where(property => !IsIgnored(property));

    private static IEnumerable<INamedTypeSymbol> Parents(INamedTypeSymbol type)
    {
        for (var parent = type; parent is not null && parent.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); parent = parent.BaseType)
        {
            yield return parent;
        }
    }

    /// <summary>A condition such as WhenWritingNull still writes everything there is.</summary>
    private static bool IsIgnored(ISymbol member) => Json(member, "JsonIgnoreAttribute") is { } ignore
        && ignore.NamedArguments.All(argument => argument is not { Key: "Condition", Value.Value: not 1 });

    private static AttributeData? Json(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(attribute =>
        attribute.AttributeClass?.Name == name && attribute.AttributeClass.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization");

    /// <summary>What the serializer has its own format for, besides the primitives of <see cref="DomainParser"/>.</summary>
    private static bool IsBuiltIn(INamedTypeSymbol type) => type.SpecialType == SpecialType.System_Char
        || type.ContainingNamespace.ToDisplayString() switch
        {
            "System" => type.Name is "Uri" or "Version" or "Half" or "Int128" or "UInt128" or "Memory" or "ReadOnlyMemory",
            "System.Collections.Generic" => type.Name == "KeyValuePair",
            "System.Text.Json" or "System.Text.Json.Nodes" => true,
            _ => false,
        };

    /// <summary>Collection interfaces have a default implementation.</summary>
    private static bool IsCollection(INamedTypeSymbol type) => type.TypeKind == TypeKind.Interface && IsFrameworkCollection(type);

    private static bool IsFrameworkCollection(INamedTypeSymbol type) => type.ContainingNamespace.ToDisplayString()
        is "System.Collections.Generic" or "System.Collections.Immutable" or "System.Collections.Concurrent";

    /// <summary>Written as a list of items, whatever properties it has.</summary>
    private static bool IsSequence(INamedTypeSymbol type) =>
        type.AllInterfaces.Prepend(type).Any(contract => contract.SpecialType == SpecialType.System_Collections_IEnumerable);
}
