using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>Finds types that would lose data as JSON, or could be written but never read again.</summary>
internal static class JsonShape
{
    private static readonly string[] Attributes = ["JsonConverterAttribute", "JsonDerivedTypeAttribute", "JsonPolymorphicAttribute"];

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
            || type.Has("IdAttribute") || type.Has("ValueAttribute`1") || DomainParser.IsPrimitive(type) || HasOwnFormat(type))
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

        return named.TypeArguments
            .Concat(named.IsRecord && !named.DeclaringSyntaxReferences.IsEmpty ? named.PublicProperties().Select(property => property.Type) : [])
            .Select(part => Problem(part, visited)).FirstOrDefault(problem => problem is not null);
    }

    private static bool HasOwnFormat(ITypeSymbol type) => type.GetAttributes().Any(attribute =>
        Attributes.Contains(attribute.AttributeClass?.Name)
        && attribute.AttributeClass!.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization");

    /// <summary>Collection interfaces have a default implementation.</summary>
    private static bool IsCollection(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Interface
        && type.ContainingNamespace.ToDisplayString() is "System.Collections.Generic" or "System.Collections.Immutable";
}
