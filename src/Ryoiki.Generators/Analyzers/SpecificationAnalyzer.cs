using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Ryoiki.Generators.Parsing;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Analyzers;

/// <summary>RYK011: finds the parts of a specification that have no SQL equivalent, before the query fails at run time.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SpecificationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Rules.Translation];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Shape, SymbolKind.NamedType);
        context.RegisterOperationAction(Lambda, OperationKind.AnonymousFunction);
    }

    private static void Shape(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.Has("SpecificationAttribute") && DomainParser.Target(type)?.AggregateOf() is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rules.Translation, type.Locations.FirstOrDefault(),
                $"{type.Name} must declare Expression<Func<TState, bool>> Criteria() about an aggregate or one of its states"));
        }
    }

    private static void Lambda(OperationAnalysisContext context)
    {
        if (context.ContainingSymbol is not IMethodSymbol { Name: "Criteria", ContainingType: { } specification }
            || !specification.Has("SpecificationAttribute"))
        {
            return;
        }

        // Every lambda is visited on its own, so nested ones are skipped here.
        foreach (var operation in ((IAnonymousFunctionOperation)context.Operation).Body.Descendants())
        {
            if (Owner(operation) == context.Operation && Problem(operation) is { } problem)
            {
                context.ReportDiagnostic(Diagnostic.Create(Rules.Translation, operation.Syntax.GetLocation(), problem));
            }
        }
    }

    /// <summary>Only what depends on the candidate must become SQL. Everything else is evaluated first and sent as a value.</summary>
    private static string? Problem(IOperation operation) => !DependsOnCandidate(operation) ? null : operation switch
    {
        IPropertyReferenceOperation { Instance.Type: { } owner } reference => IsColumn(owner, reference.Property)
            ? null
            : reference.Instance is IPropertyReferenceOperation { Instance.Type: { } holder } record && IsColumn(holder, record.Property) && owner.IsRecord
                ? $"{owner.Name}.{reference.Property.Name} is inside of a JSON column, which queries cannot look into. Put [Columns] on {owner.Name} to give it columns of its own"
            : $"{owner.Name}.{reference.Property.Name} is not stored, so it cannot be used in a query",
        IInvocationOperation call => IsTranslatable(call)
            ? null
            : $"{call.TargetMethod.Name} has no SQL equivalent here. Use comparisons, boolean logic, Contains on a list of values, and Any, All or Count over child entities",
        IFieldReferenceOperation field => $"{field.Field.Name} is not stored, so it cannot be used in a query",
        IBinaryOperation { OperatorKind: not (BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals) } binary
            when (Enum(binary.LeftOperand.Type) ?? Enum(binary.RightOperand.Type)) is { } compared =>
            $"{compared.Name} is stored by name, so SQL would compare the names and not the order of its members. Use == for each member you mean",
        IConversionOperation { IsImplicit: false } conversion when Enum(conversion.Operand.Type) is { } converted && Enum(conversion.Type) is null =>
            $"{converted.Name} is stored by name, so SQL has no number for it. Compare the {converted.Name} itself",
        IObjectCreationOperation or IDynamicInvocationOperation or IArrayElementReferenceOperation or IAwaitOperation =>
            "This cannot be expressed in SQL",
        _ => null,
    };

    private static ITypeSymbol? Enum(ITypeSymbol? type) => type?.Unwrap().Type is { TypeKind: TypeKind.Enum } found ? found : null;

    private static bool IsColumn(ITypeSymbol owner, IPropertySymbol property) =>
        (owner is INamedTypeSymbol named && (owner.AggregateOf() is not null || owner.Has("EntityAttribute") || owner.Has("ColumnsAttribute"))
            && named.PrimaryParameters().Any(parameter => parameter.Name == property.Name))
        || (property.Name == "Count" && (owner.IsRyoiki("EntityList`1") || owner.IsRyoiki("NonEmpty`1")))
        || (property.Name == "Value" && (owner.Has("ValueAttribute`1") || owner.Has("IdAttribute")))
        || (owner.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && property.Name is "Value" or "HasValue")
        || (owner.SpecialType == SpecialType.System_String && property.Name == "Length");

    private static bool IsTranslatable(IInvocationOperation call) =>
        call.TargetMethod switch
        {
            { Name: "Any" or "All" or "Count", ContainingType: { Name: "Enumerable" } } => true,
            { Name: "Contains" or "StartsWith" or "EndsWith", ContainingType.SpecialType: SpecialType.System_String, Parameters.Length: 1 } => true,
            { Name: "Contains" } => Collection(call) is { } collection && !DependsOnCandidate(collection),
            { Name: "IsSatisfiedBy" } => call.Instance is { Type: { } type } instance && type.Has("SpecificationAttribute")
                && !DependsOnCandidate(instance),
            _ => false,
        };

    /// <summary>What a value is looked for in. C# prefers the method for spans when it is an array. One that compares its own way does not count.</summary>
    private static IOperation? Collection(IInvocationOperation call) => call.TargetMethod switch
    {
        { IsStatic: true, ContainingType.Name: "Enumerable" or "MemoryExtensions" }
            when call.Arguments.Skip(2).All(argument => argument.ArgumentKind == ArgumentKind.DefaultValue) => call.Arguments[0],
        { IsStatic: false, Parameters.Length: 1, ContainingType.ContainingNamespace: { } space }
            when space.ToDisplayString() is "System.Collections.Generic" or "System.Collections.Immutable" => call.Instance,
        _ => null,
    };

    private static bool DependsOnCandidate(IOperation operation) =>
        operation.DescendantsAndSelf().Any(node =>
            node is IParameterReferenceOperation { Parameter.ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.LambdaMethod } });

    private static IOperation? Owner(IOperation operation)
    {
        var current = operation.Parent;
        while (current is not null and not IAnonymousFunctionOperation)
        {
            current = current.Parent;
        }

        return current;
    }
}
