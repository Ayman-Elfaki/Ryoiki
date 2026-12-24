using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>What the behaviors around a feature get to see.</summary>
/// <param name="Message">Its command or query, or <c>Success</c> if it has none. The same goes for its response.</param>
internal sealed record WrappedFeature(INamedTypeSymbol Type, ITypeSymbol Message, ITypeSymbol Response);

/// <summary>
/// Finds behaviors that cannot be created for a feature, which generated code would only show as an error of its own. Only
/// the analyzer can tell, because the message or response may get an interface from the generator.
/// </summary>
internal static class BehaviorFit
{
    /// <summary>The behaviors that the attributes of a feature or module stand for.</summary>
    public static IEnumerable<INamedTypeSymbol> Of(INamedTypeSymbol type) => type.GetAttributes()
        .Select(attribute => attribute.AttributeClass?.Attribute("BehaviorAttribute")?.ConstructorArguments.FirstOrDefault().Value)
        .OfType<INamedTypeSymbol>().Where(behavior => behavior.Arity == 2).Select(behavior => behavior.OriginalDefinition);

    /// <summary>The end of a sentence that starts with the feature's name, or null when it fits.</summary>
    public static string? Problem(INamedTypeSymbol behavior, WrappedFeature feature, Compilation compilation)
    {
        if (!compilation.IsSymbolAccessibleWithin(behavior, feature.Type))
        {
            return $"is wrapped by {behavior.Name}, which is private, so generated code cannot use it. Make it internal";
        }

        if (behavior.IsAbstract || !behavior.AllInterfaces.Any(contract => contract.IsRyoiki("IBehavior`2")
            && contract.TypeArguments.Zip(behavior.TypeParameters, SymbolEqualityComparer.Default.Equals).All(same => same)))
        {
            return $"is wrapped by {behavior.Name}, which must be a class that implements IBehavior<{string.Join(", ", behavior.TypeParameters.Select(parameter => parameter.Name))}>";
        }

        ImmutableArray<ITypeSymbol> arguments = [feature.Message, feature.Response];
        for (var i = 0; i < arguments.Length; i++)
        {
            if (Unmet(behavior.TypeParameters[i], arguments, compilation) is { } unmet)
            {
                return $"is wrapped by {behavior.Name}, whose {behavior.TypeParameters[i].Name} must be {unmet}, but {arguments[i].ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)} is not. Change one of them, or put the behavior only on features that fit";
            }
        }

        return null;
    }

    private static string? Unmet(ITypeParameterSymbol parameter, ImmutableArray<ITypeSymbol> arguments, Compilation compilation)
    {
        var argument = arguments[parameter.Ordinal];
        if (parameter.HasReferenceTypeConstraint && !argument.IsReferenceType)
        {
            return "a class";
        }

        if ((parameter.HasValueTypeConstraint && !argument.IsValueType) || (parameter.HasUnmanagedTypeConstraint && !argument.IsUnmanagedType))
        {
            return parameter.HasUnmanagedTypeConstraint ? "an unmanaged struct" : "a struct";
        }

        if (parameter.HasConstructorConstraint && !argument.IsValueType
            && !(argument is INamedTypeSymbol { IsAbstract: false } type
                && type.InstanceConstructors.Any(constructor => constructor is { Parameters.IsEmpty: true, DeclaredAccessibility: Accessibility.Public })))
        {
            return "a class with a public constructor without parameters";
        }

        return parameter.ConstraintTypes.Select(constraint => Substitute(constraint, arguments)).FirstOrDefault(constraint => !Is(argument, constraint, compilation))
            ?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
    }

    private static bool Is(ITypeSymbol type, ITypeSymbol constraint, Compilation compilation) =>
        compilation.ClassifyConversion(type, constraint) is { IsImplicit: true, IsUserDefined: false } conversion
        && (conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing);

    /// <summary>A constraint can be about the other parameter, as in <c>where TMessage : IQuery&lt;TResponse&gt;</c>.</summary>
    private static ITypeSymbol Substitute(ITypeSymbol constraint, ImmutableArray<ITypeSymbol> arguments) => constraint switch
    {
        ITypeParameterSymbol parameter => arguments[parameter.Ordinal],
        INamedTypeSymbol { IsGenericType: true, ContainingType: null } generic =>
            generic.OriginalDefinition.Construct([.. generic.TypeArguments.Select(argument => Substitute(argument, arguments))]),
        _ => constraint,
    };
}
