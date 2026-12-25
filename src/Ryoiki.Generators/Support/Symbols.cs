using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Ryoiki.Generators.Models;

namespace Ryoiki.Generators.Support;

internal static class Symbols
{
    private static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>The fully qualified name, without a nullable marker of its own.</summary>
    public static string FullName(this ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(Format);

    /// <summary>The same with whether it may be null, as an argument of a generic type.</summary>
    public static string AnnotatedName(this ITypeSymbol type) => type.ToDisplayString(Format);

    public static bool IsRyoiki(this ISymbol? symbol, string metadataName) =>
        symbol is not null && symbol.MetadataName == metadataName
        && symbol.ContainingNamespace is { Name: "Ryoiki", ContainingNamespace.IsGlobalNamespace: true };

    public static AttributeData? Attribute(this ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().FirstOrDefault(attribute => attribute.AttributeClass.IsRyoiki(metadataName));

    /// <summary>All of them, for an attribute that a declaration can have several times.</summary>
    public static IEnumerable<AttributeData> Attributes(this ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().Where(attribute => attribute.AttributeClass.IsRyoiki(metadataName));

    public static bool Has(this ISymbol symbol, string metadataName) => symbol.Attribute(metadataName) is not null;

    public static T? Named<T>(this AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(argument => argument.Key == name).Value.Value is T value ? value : default;

    /// <summary>Whether the type is a module's own database class.</summary>
    public static bool IsModuleDatabase(this ITypeSymbol type) =>
        type is { IsAbstract: false, BaseType: { Name: "ModuleDbContext", ContainingNamespace: var ns } }
        && ns.ToDisplayString() == "Ryoiki.EntityFrameworkCore";

    /// <summary>Whether it is a class that the generator has made for a table.</summary>
    public static bool IsRow(this ITypeSymbol type)
    {
        foreach (var contract in type.AllInterfaces)
        {
            if (contract.Name == "IRow" && contract.ContainingNamespace.ToDisplayString() == "Ryoiki.EntityFrameworkCore")
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAggregate(this ITypeSymbol type) => type.Has("AggregateAttribute") || type.Has("WorkflowAttribute");

    /// <summary>The aggregate that a state belongs to, or the aggregate itself.</summary>
    public static INamedTypeSymbol? AggregateOf(this ITypeSymbol type) => type switch
    {
        INamedTypeSymbol self when self.IsAggregate() => self,
        { ContainingType: { } parent } when parent.IsAggregate()
            && SymbolEqualityComparer.Default.Equals(type.BaseType, parent) => parent,
        _ => null,
    };

    /// <summary>The state that a decision is about, also if it is to be removed.</summary>
    public static ITypeSymbol Subject(this ITypeSymbol decided) =>
        decided.IsRyoiki("Removed`1") ? ((INamedTypeSymbol)decided).TypeArguments[0] : decided;

    public static IEnumerable<INamedTypeSymbol> States(this INamedTypeSymbol aggregate) =>
        aggregate.GetTypeMembers().Where(type =>
            type.IsRecord && SymbolEqualityComparer.Default.Equals(type.BaseType, aggregate));

    /// <summary>
    /// The primary constructor's parameters. A compiled assembly does not say which constructor is primary, so there it
    /// is the longest one whose parameters all have a property of the same name and type. States inherit their Id.
    /// </summary>
    public static ImmutableArray<IParameterSymbol> PrimaryParameters(this INamedTypeSymbol type)
    {
        var primary = !type.DeclaringSyntaxReferences.IsEmpty
            ? type.InstanceConstructors.FirstOrDefault(constructor => constructor.DeclaringSyntaxReferences
                .Any(reference => reference.GetSyntax() is TypeDeclarationSyntax))
            : type.IsRecord
                ? type.InstanceConstructors.OrderByDescending(constructor => constructor.Parameters.Length)
                    .FirstOrDefault(constructor => constructor.Parameters.All(parameter => type.PublicProperties().Concat(type.BaseType?.PublicProperties() ?? []).Any(property =>
                        property.Name == parameter.Name && SymbolEqualityComparer.Default.Equals(property.Type, parameter.Type))))
                : null;
        return primary?.Parameters ?? [];
    }

    /// <summary>The ID type of an aggregate or entity: the type of its first primary parameter.</summary>
    public static INamedTypeSymbol? IdType(this INamedTypeSymbol type) =>
        type.PrimaryParameters().FirstOrDefault() is { Name: "Id", Type: INamedTypeSymbol id } && id.Has("IdAttribute")
            ? id
            : null;

    public static IEnumerable<IPropertySymbol> PublicProperties(this ITypeSymbol type) =>
        type.GetMembers().OfType<IPropertySymbol>().Where(property =>
            !property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public);

    /// <summary>
    /// Properties that can be set, but are not a parameter of the primary constructor, also those of parent types. What is
    /// created from the parameters alone, such as a loaded state or a request, does not have them.
    /// </summary>
    public static IEnumerable<IPropertySymbol> SetApart(this INamedTypeSymbol type)
    {
        var parameters = type.PrimaryParameters();
        for (var parent = type; parent is not null; parent = parent.BaseType)
        {
            foreach (var property in parent.GetMembers().OfType<IPropertySymbol>())
            {
                if (property is { IsStatic: false, IsIndexer: false, SetMethod: not null }
                    && !parameters.Any(parameter => parameter.Name == property.Name))
                {
                    yield return property;
                }
            }
        }
    }

    /// <summary>Whether the property has a field of its own. Not known for compiled assemblies, where the answer is no.</summary>
    public static bool HasStorage(this IPropertySymbol property) => property.ContainingType.GetMembers().OfType<IFieldSymbol>()
        .Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));

    /// <summary>Unwraps <c>T?</c> for structs and reports whether the type allows null.</summary>
    public static (ITypeSymbol Type, bool Nullable) Unwrap(this ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? (nullable.TypeArguments[0], true)
            : (type, type.NullableAnnotation == NullableAnnotation.Annotated);

    /// <summary>Unwraps <c>Task&lt;T&gt;</c>, <c>ValueTask&lt;T&gt;</c> and their non-generic forms, whose result is null.</summary>
    public static (ITypeSymbol? Type, bool Async) UnwrapTask(this ITypeSymbol type) => type switch
    {
        INamedTypeSymbol { Name: "Task" or "ValueTask", ContainingNamespace: var ns } task
            when ns.ToDisplayString() == "System.Threading.Tasks" => (task.TypeArguments.FirstOrDefault(), true),
        { SpecialType: SpecialType.System_Void } => (null, false),
        _ => (type, false),
    };

    public static TypeDeclaration Declaration(this INamedTypeSymbol type)
    {
        var parents = new Stack<string>();
        for (var parent = type.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            parents.Push(Header(parent));
        }

        return new TypeDeclaration(
            type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(),
            parents.ToEquatable(),
            Header(type),
            type.Name,
            type.FullName(),
            type.IsPublic());
    }

    /// <summary>Whether code in other assemblies can see the type.</summary>
    public static bool IsPublic(this ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.NotApplicable))
            {
                return false;
            }
        }

        return type switch
        {
            IArrayTypeSymbol array => array.ElementType.IsPublic(),
            INamedTypeSymbol { IsGenericType: true } generic => generic.TypeArguments.All(IsPublic),
            _ => true,
        };
    }

    /// <summary>Whether generated code in other files of the same assembly can name the type.</summary>
    public static bool IsReachable(this ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal
                || current is INamedTypeSymbol { IsFileLocal: true })
            {
                return false;
            }
        }

        return type switch
        {
            IArrayTypeSymbol array => array.ElementType.IsReachable(),
            INamedTypeSymbol { IsGenericType: true } generic => generic.TypeArguments.All(IsReachable),
            _ => true,
        };
    }

    /// <summary>Why nothing can be generated for a type of this name or in this place, as the end of a sentence that starts with its name.</summary>
    /// <param name="isUsed">Whether generated code outside of the type uses it.</param>
    public static string? Unnameable(this INamedTypeSymbol type, bool isUsed)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            var place = SymbolEqualityComparer.Default.Equals(current, type) ? "is" : $"is nested in {current.Name}, which is";
            if (current.Arity > 0)
            {
                return $"{place} generic. Generated code would not know what to use for {current.TypeParameters[0].Name}";
            }

            if (current.Name.IsKeyword())
            {
                return $"{place} named like a keyword of C#, which generated code cannot use. Choose another name";
            }
        }

        return isUsed && !type.IsReachable() ? "is private or nested in a private type, so generated code cannot use it. Make it internal" : null;
    }

    public static bool IsKeyword(this string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None;

    /// <summary>The name of a member as C#, where <c>event</c> has to be written <c>@event</c>.</summary>
    public static string Escaped(this string name) => name.IsKeyword() ? "@" + name : name;

    /// <summary>Names a type in source, even one that this generator has yet to produce, such as <c>OrdersDb.Reads</c>.</summary>
    public static string SourceName(this IParameterSymbol parameter, Compilation compilation)
    {
        if (!ContainsError(parameter.Type)
            || parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ParameterSyntax { Type: { } syntax })
        {
            return parameter.Type.FullName();
        }

#pragma warning disable RS1030 // Parsing is shared with analyzers, but only generators meet unresolved types.
        var model = compilation.GetSemanticModel(syntax.SyntaxTree);
#pragma warning restore RS1030
        return syntax is QualifiedNameSyntax qualified && model.GetSymbolInfo(qualified.Left).Symbol is ITypeSymbol left
            ? $"{left.FullName()}.{qualified.Right}"
            : syntax.ToString();
    }

    public static string Literal(this string? text) => text is null ? "null" : SymbolDisplay.FormatLiteral(text, true);

    private static bool ContainsError(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Error || (type is INamedTypeSymbol named && named.TypeArguments.Any(ContainsError));

    private static string Header(INamedTypeSymbol type) =>
        $"partial {(type.IsRecord ? type.IsValueType ? "record struct" : "record" : type.TypeKind == TypeKind.Struct ? "struct" : "class")} {type.Name}";
}
