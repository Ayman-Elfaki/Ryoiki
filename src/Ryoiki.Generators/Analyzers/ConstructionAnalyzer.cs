using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Analyzers;

/// <summary>
/// RYK001, RYK002, RYK006 and RYK014. C# cannot keep a record's constructor and <c>with</c> private to its aggregate, so this does.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConstructionAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> TrackingMethods =
    [
        "Set", "Entry", "Find", "FindAsync", "Add", "AddAsync", "AddRange", "AddRangeAsync", "Attach", "AttachRange",
        "Update", "UpdateRange", "Remove", "RemoveRange",
    ];

    private static readonly ImmutableHashSet<string> ListChanges =
    [
        "Add", "AddRange", "Clear", "Insert", "InsertRange", "Remove", "RemoveAll", "RemoveAt", "RemoveRange", "Reverse", "Sort",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Rules.Construction, Rules.DefaultId, Rules.Writes, Rules.Ignored];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(Creation, OperationKind.ObjectCreation);
        context.RegisterOperationAction(With, OperationKind.With);
        context.RegisterOperationAction(Conversion, OperationKind.Conversion);
        context.RegisterOperationAction(Invocation, OperationKind.Invocation);
        context.RegisterOperationAction(MethodReference, OperationKind.MethodReference);
        context.RegisterOperationAction(Property, OperationKind.PropertyReference);
        context.RegisterOperationAction(Statement, OperationKind.ExpressionStatement);
        context.RegisterOperationAction(Default, OperationKind.DefaultValue);
        context.RegisterOperationAction(
            Assignment, OperationKind.SimpleAssignment, OperationKind.CompoundAssignment, OperationKind.CoalesceAssignment,
            OperationKind.Increment, OperationKind.Decrement);
    }

    private static void Creation(OperationAnalysisContext context)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (creation.Type is not { } type)
        {
            return;
        }

        if (type.Has("IdAttribute") && creation.Arguments.IsEmpty)
        {
            Report(context, Rules.DefaultId, $"new {type.Name}() is an empty identity. Use {type.Name}.New()");
        }
        else if (IsRow(type))
        {
            Report(context, Rules.Writes, $"{type.Name} is written by generated code only. Change the aggregate and save its decision");
        }
        else if (IsAccepted(type, out var state))
        {
            Wrapping(context, state!);
        }
        else
        {
            Domain(context, type, "Creating");
        }
    }

    private static void With(OperationAnalysisContext context)
    {
        if (((IWithOperation)context.Operation).Operand.Type is not { } type)
        {
            return;
        }

        if (IsAccepted(type, out var state))
        {
            Wrapping(context, state!, "Changing a decision about");
        }
        else
        {
            Domain(context, type, "Changing");
        }
    }

    private static bool IsAccepted(ITypeSymbol type, out ITypeSymbol? state)
    {
        state = type is { Name: "Accepted", ContainingType: { } decision } && decision.IsRyoiki("Decision`1") ? decision.TypeArguments[0] : null;
        return state is not null;
    }

    private static void Conversion(OperationAnalysisContext context)
    {
        var conversion = (IConversionOperation)context.Operation;
        if (conversion.OperatorMethod?.ContainingType is { } target && target.IsRyoiki("Decision`1")
            && conversion.Operand.Type?.Subject().AggregateOf() is not null)
        {
            Wrapping(context, conversion.Operand.Type);
        }
        else if (conversion is { Type: INamedTypeSymbol { IsTupleType: true } to, Operand.Type: INamedTypeSymbol { IsTupleType: true } from })
        {
            // Converting a whole tuple converts its elements without an operation for each.
            foreach (var (source, result) in from.TupleElements.Zip(to.TupleElements, (source, result) => (source.Type, result.Type)))
            {
                if (result.IsRyoiki("Decision`1") && source.Subject().AggregateOf() is not null)
                {
                    Wrapping(context, source);
                }
            }
        }
    }

    private static void Invocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        switch (method.Name)
        {
            case "Raise" or "AsRemoved" or "Rehydrate":
                Bypass(context, method);
                break;
            case "SaveChanges" or "SaveChangesAsync" when invocation.Instance?.Type is { } instance && IsModuleDatabase(instance):
                Report(context, Rules.Writes, "The generated pipeline saves changes after the handler. Return a decision instead");
                break;
            case "ExecuteUpdate" or "ExecuteUpdateAsync" or "ExecuteDelete" or "ExecuteDeleteAsync"
                when method.TypeArguments is [var row, ..] && IsRow(row):
                Report(context, Rules.Writes, $"{method.Name} would change {row.Name} behind the aggregate's back");
                break;
            case "AsTracking" when method.TypeArguments is [var tracked, ..] && IsRow(tracked):
                Report(context, Rules.Writes, $"Changes to a tracked {tracked.Name} would be saved without its aggregate. Query it untracked");
                break;
            case var name when TrackingMethods.Contains(name) && invocation.Instance?.Type is { } database
                && IsModuleDatabase(database) && MayConcernRow(invocation):
                Report(context, Rules.Writes, $"{name} gives access to tracked rows. Query with {database.Name}.Reads, and change data through decisions");
                break;
            case var name when ListChanges.Contains(name)
                && invocation.Instance is IPropertyReferenceOperation { Property: { ContainingType: { } owner } list } && IsRow(owner):
                Report(context, Rules.Writes, $"{owner.Name}.{list.Name} is written by generated code only. Change the aggregate and save its decision");
                break;
        }
    }

    /// <summary>Handing a method to something else that calls it is no different from calling it.</summary>
    private static void MethodReference(OperationAnalysisContext context) =>
        Bypass(context, ((IMethodReferenceOperation)context.Operation).Method);

    private static void Bypass(OperationAnalysisContext context, IMethodSymbol method)
    {
        if (method.Name == "Raise" && method.ContainingType.IsRyoiki("DecisionExtensions"))
        {
            Wrapping(context, method.TypeArguments[0]);
        }
        else if (method.Name == "AsRemoved" && method.ContainingType.IsRyoiki("DecisionExtensions")
            && method.TypeArguments[0].AggregateOf() is { } removed && !IsInside(context, removed))
        {
            Report(context, Rules.Construction, $"Removing a {method.TypeArguments[0].Name} outside {removed.Name} bypasses its rules. Call a method of the aggregate that decides it");
        }
        else if (method.Name == "Rehydrate" && method.ContainingType.Has("ValueAttribute`1") && !IsInside(context, method.ContainingType))
        {
            Report(context, Rules.Construction, $"{method.ContainingType.Name}.Rehydrate skips validation and is for stored data only. Use {method.ContainingType.Name}.Parse");
        }
    }

    /// <summary>Decisions change nothing by themselves, so one that nobody takes is a change that never happens.</summary>
    private static void Statement(OperationAnalysisContext context)
    {
        var value = ((IExpressionStatementOperation)context.Operation).Operation;
        while (value is IConditionalAccessOperation access)
        {
            value = access.WhenNotNull;
        }

        if (value is not IAssignmentOperation && value.Type?.UnwrapTask().Type is INamedTypeSymbol { TypeArguments: [var state] } type
            && (type.IsRyoiki("Decision`1") || type.IsRyoiki("AllOrNothing`1")))
        {
            Report(context, Rules.Ignored, $"This decides about {state.Name}, but the decision is ignored, so nothing would change. Return it, chain the next one with Then, or write _ = if that is intended");
        }
    }

    private static void Property(OperationAnalysisContext context)
    {
        var reference = (IPropertyReferenceOperation)context.Operation;
        if (reference.Property.Name == "ChangeTracker" && reference.Instance?.Type is { } type && IsModuleDatabase(type))
        {
            Report(context, Rules.Writes, "The change tracker belongs to the generated pipeline. Use IUnitOfWork.Discard to drop changes");
        }
    }

    /// <summary>Entities of your own are fine. An argument whose type hides what it is counts as a row.</summary>
    private static bool MayConcernRow(IInvocationOperation invocation)
    {
        if (invocation.TargetMethod.TypeArguments is [var entity])
        {
            return IsRow(entity);
        }

        foreach (var operation in invocation.Arguments.SelectMany(argument => argument.Descendants()))
        {
            if (operation is not (IConversionOperation or IArrayCreationOperation or IArrayInitializerOperation)
                && operation.Type is { } type
                && (IsRow(type) || type.SpecialType == SpecialType.System_Object
                    || (type is INamedTypeSymbol { TypeArguments: [var item] } && IsRow(item))))
            {
                return true;
            }
        }

        return false;
    }

    private static void Default(OperationAnalysisContext context)
    {
        if (context.Operation.Type is { } type && type.Has("IdAttribute"))
        {
            Report(context, Rules.DefaultId, $"default is an empty {type.Name}. Use {type.Name}.New(), or make the value nullable");
        }
    }

    private static void Assignment(OperationAnalysisContext context)
    {
        var target = context.Operation switch
        {
            IAssignmentOperation assignment => assignment.Target,
            IIncrementOrDecrementOperation increment => increment.Target,
            _ => null,
        };
        if (target is IPropertyReferenceOperation { Property: { ContainingType: { } type } property } && IsRow(type))
        {
            Report(context, Rules.Writes, $"{type.Name}.{property.Name} is written by generated code only. Change the aggregate and save its decision");
        }
    }

    private static void Domain(OperationAnalysisContext context, ITypeSymbol type, string action)
    {
        if (type.AggregateOf() is { } aggregate)
        {
            if (!IsInside(context, aggregate))
            {
                Report(context, Rules.Construction, $"{action} {aggregate.Name}.{type.Name} outside {aggregate.Name} bypasses its rules. Call a factory or transition");
            }
        }
        else if ((type.Has("EntityAttribute") || type.Has("ValueAttribute`1"))
            && !IsInside(context, type) && !(type.Has("EntityAttribute") && IsInsideAnyAggregate(context)))
        {
            Report(context, Rules.Construction, $"{action} {type.Name} here bypasses its rules. Do it in {type.Name}{(type.Has("EntityAttribute") ? " or its aggregate" : "")}");
        }
    }

    private static void Wrapping(OperationAnalysisContext context, ITypeSymbol state, string? action = null)
    {
        if (state.Subject().AggregateOf() is { } aggregate && !IsInside(context, aggregate))
        {
            Report(context, Rules.Construction, $"{(action is null ? $"Turning a {state.Subject().Name} into a decision" : $"{action} {state.Subject().Name}")} outside {aggregate.Name} could lose events. Return the decision the aggregate made");
        }
    }

    private static bool IsInside(OperationAnalysisContext context, ITypeSymbol owner)
    {
        for (var type = context.ContainingSymbol as INamedTypeSymbol ?? context.ContainingSymbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(type, owner))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideAnyAggregate(OperationAnalysisContext context)
    {
        for (var type = context.ContainingSymbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (type.IsAggregate())
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRow(ITypeSymbol type)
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

    private static bool IsModuleDatabase(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.Name == "ModuleDbContext" && current.ContainingNamespace.ToDisplayString() == "Ryoiki.EntityFrameworkCore")
            {
                return true;
            }
        }

        return false;
    }

    private static void Report(OperationAnalysisContext context, DiagnosticDescriptor rule, string message) =>
        context.ReportDiagnostic(Diagnostic.Create(rule, context.Operation.Syntax.GetLocation(), message));
}
