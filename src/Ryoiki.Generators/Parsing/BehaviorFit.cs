using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ryoiki.Generators.Models;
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
        .OfType<INamedTypeSymbol>().Select(behavior => behavior.OriginalDefinition)
        .Select(behavior => Kind(behavior) is { } kind && kind != (wrapped.Response is null ? BehaviorKind.Feature : BehaviorKind.Work)
            ? Problem(behavior, kind, wrapped, compilation) : null).OfType<string>();

    /// <summary>How a behavior can look, for messages.</summary>
    public const string Shapes = "B<TMessage, TOutcome> : IBehavior<TMessage, TOutcome> for everything, B<TMessage, TResponse> : IBehavior<TMessage, Result<TResponse>> for features, or B<TMessage> : IBehavior<TMessage, Delivery> for event handlers, jobs and workflows";

    /// <summary>What a behavior is for, which its interface says. Null if it is no behavior that generated code could create.</summary>
    public static BehaviorKind? Kind(INamedTypeSymbol behavior)
    {
        if (behavior.IsAbstract || behavior.TypeKind != TypeKind.Class || behavior.ContainingType is { IsGenericType: true })
        {
            return null;
        }

        foreach (var contract in behavior.AllInterfaces.Where(contract => contract.IsRyoiki("IBehavior`2")
            && behavior.Arity > 0 && Same(contract.TypeArguments[0], behavior.TypeParameters[0])))
        {
            var outcome = contract.TypeArguments[1];
            BehaviorKind? kind = behavior.TypeParameters switch
            {
                [_] when outcome.IsRyoiki("Delivery") => BehaviorKind.Work,
                [_, var second] when Same(outcome, second) => BehaviorKind.Any,
                [_, var second] when outcome is INamedTypeSymbol { TypeArguments: [var response] } && outcome.IsRyoiki("Result`1") && Same(response, second) => BehaviorKind.Feature,
                _ => null,
            };
            if (kind is not null)
            {
                return kind;
            }
        }

        return null;

        static bool Same(ITypeSymbol one, ITypeSymbol other) => SymbolEqualityComparer.Default.Equals(one, other);
    }

    private static string? Problem(INamedTypeSymbol behavior, BehaviorKind kind, Wrapped wrapped, Compilation compilation)
    {
        if (!compilation.IsSymbolAccessibleWithin(behavior, wrapped.Type))
        {
            return $"is wrapped by {behavior.Name}, which is private, so generated code cannot use it. Make it internal";
        }

        ImmutableArray<ITypeSymbol> arguments = (kind, wrapped.Response) switch
        {
            (BehaviorKind.Work, _) => [wrapped.Message],
            (BehaviorKind.Feature, { } response) => [wrapped.Message, response],
            (_, { } response) => [wrapped.Message, compilation.GetTypeByMetadataName("Ryoiki.Result`1")!.Construct(response)],
            _ => [wrapped.Message, compilation.GetTypeByMetadataName("Ryoiki.Delivery")!],
        };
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
