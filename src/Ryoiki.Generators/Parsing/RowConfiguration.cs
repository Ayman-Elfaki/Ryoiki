using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>
/// Classes that add something to the mapping of a generated row. Those of other entities are left alone, because they may belong to a
/// database that has nothing to do with the module.
/// </summary>
internal static class RowConfiguration
{
    /// <summary>
    /// The name of a class that generated code applies, or null. The rows are only being generated, so all that is known of one is that it
    /// does not exist yet.
    /// </summary>
    public static string? Parse(INamedTypeSymbol type) =>
        IsOf(type, static entity => entity.TypeKind == TypeKind.Error) && Problem(type) is null ? type.FullName() : null;

    /// <summary>Why generated code cannot apply it, as the end of a sentence that starts with its name. Null if it can, or is about something else.</summary>
    public static string? Misfit(INamedTypeSymbol type) =>
        IsOf(type, static entity => entity.TypeKind != TypeKind.TypeParameter && entity.IsRow()) ? Problem(type) : null;

    /// <summary>An abstract class is there for others to derive from.</summary>
    private static bool IsOf(INamedTypeSymbol type, Func<ITypeSymbol, bool> isRow) =>
        type is { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } && Entities(type).Any(isRow);

    private static IEnumerable<ITypeSymbol> Entities(INamedTypeSymbol type) => type.AllInterfaces
        .Where(contract => contract.MetadataName == "IEntityTypeConfiguration`1"
            && contract.ContainingNamespace.ToDisplayString() == "Microsoft.EntityFrameworkCore")
        .Select(contract => contract.TypeArguments[0]);

    private static string? Problem(INamedTypeSymbol type)
    {
        if (type.IsRecord || type.TypeKind != TypeKind.Class)
        {
            return "configures a row, but is not a plain class. Make it a class";
        }

        if (type.Unnameable(isUsed: true) is { } unnameable)
        {
            return unnameable;
        }

        if (Entities(type).Skip(1).Any())
        {
            return "configures several entities. Write a class for each";
        }

        return type.InstanceConstructors.Any(constructor => constructor.Parameters.All(parameter => parameter.IsOptional)
            && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
            ? null
            : "configures a row, but has no public or internal constructor without parameters, so generated code cannot create it. What needs the database class itself, such as a filter by tenant, belongs in OnRowsConfigured";
    }
}
