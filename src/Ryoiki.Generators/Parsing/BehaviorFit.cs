using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>What the behaviors around a feature, event handler or job get to see.</summary>
/// <param name="Message">Its message, or <c>Success</c> if it has none. The same goes for the response of a feature.</param>
/// <param name="Response">Null if it is not a feature.</param>
internal sealed record Wrapped(INamedTypeSymbol Type, ITypeSymbol Message, ITypeSymbol? Response);

/// <summary>
/// Finds behaviors that cannot be created for what they are around, which generated code would only show as an error of its own. Only
/// the analyzer can tell, because the message or response may get an interface from the generator.
/// </summary>
internal static class BehaviorFit
{
    /// <summary>What is wrong with the behaviors that the attributes of a type or its module stand for. Each is the end of a sentence that starts with the name of what they are around.</summary>
    public static IEnumerable<string> Problems(INamedTypeSymbol type, Wrapped wrapped, Compilation compilation) => type.GetAttributes()
        .SelectMany(attribute => attribute.AttributeClass?.Attributes("BehaviorAttribute") ?? [])
        .Select(marker => marker.ConstructorArguments.FirstOrDefault().Value)
        .OfType<INamedTypeSymbol>().Where(behavior => behavior.Arity == (wrapped.Response is null ? 1 : 2))
        .Select(behavior => Problem(behavior.OriginalDefinition, wrapped, compilation)).OfType<string>();

    private static string? Problem(INamedTypeSymbol behavior, Wrapped wrapped, Compilation compilation)
    {
        if (!compilation.IsSymbolAccessibleWithin(behavior, wrapped.Type))
        {
            return $"is wrapped by {behavior.Name}, which is private, so generated code cannot use it. Make it internal";
        }

        if (behavior.IsAbstract || !behavior.AllInterfaces.Any(contract => contract.IsRyoiki(wrapped.Response is null ? "IWorkBehavior`1" : "IBehavior`2")
            && contract.TypeArguments.Zip(behavior.TypeParameters, SymbolEqualityComparer.Default.Equals).All(same => same)))
        {
            return $"is wrapped by {behavior.Name}, which must be a class that implements {(wrapped.Response is null ? "IWorkBehavior" : "IBehavior")}<{string.Join(", ", behavior.TypeParameters.Select(parameter => parameter.Name))}>";
        }

        ImmutableArray<ITypeSymbol> arguments = wrapped.Response is null ? [wrapped.Message] : [wrapped.Message, wrapped.Response];
        for (var i = 0; i < arguments.Length; i++)
        {
            if (Unmet(behavior.TypeParameters[i], arguments, compilation) is { } unmet)
            {
                return $"is wrapped by {behavior.Name}, whose {behavior.TypeParameters[i].Name} must be {unmet}, but {arguments[i].ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)} is not. Change one of them, or put the behavior only on what fits";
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
