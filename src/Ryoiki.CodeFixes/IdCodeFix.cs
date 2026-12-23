using System.Collections.Immutable;
using System.Composition;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ryoiki.CodeFixes;

/// <summary>RYK002: replaces an empty ID with a new one.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class IdCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ["RYK002"];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root?.FindNode(context.Span, getInnermostNodeForTie: true) is not ExpressionSyntax empty
            || model?.GetTypeInfo(empty, context.CancellationToken) is not { } types
            || (types.Type ?? types.ConvertedType) is not INamedTypeSymbol type
            // The default of a parameter must be a constant.
            || empty.FirstAncestorOrSelf<EqualsValueClauseSyntax>() is { Parent: ParameterSyntax }
            || IsCompared(empty))
        {
            return;
        }

        var create = SyntaxFactory.ParseExpression($"{type.ToMinimalDisplayString(model, empty.SpanStart)}.New()").WithTriviaFrom(empty);
        context.RegisterCodeFix(
            CodeAction.Create(
                $"Use {type.Name}.New()",
                _ => Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(empty, create))),
                nameof(IdCodeFix)),
            context.Diagnostics);
    }

    /// <summary>Nothing equals a new ID, so there the fix would compile and quietly change what the code does.</summary>
    private static bool IsCompared(ExpressionSyntax empty)
    {
        SyntaxNode operand = empty;
        while (operand.Parent is ParenthesizedExpressionSyntax)
        {
            operand = operand.Parent;
        }

        return operand.Parent switch
        {
            BinaryExpressionSyntax comparison =>
                comparison.IsKind(SyntaxKind.EqualsExpression) || comparison.IsKind(SyntaxKind.NotEqualsExpression),
            ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } => call.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText.EndsWith("Equals", System.StringComparison.Ordinal),
                IdentifierNameSyntax name => name.Identifier.ValueText.EndsWith("Equals", System.StringComparison.Ordinal),
                _ => false,
            },
            _ => false,
        };
    }
}
