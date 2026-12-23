using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;

namespace Ryoiki.CodeFixes;

/// <summary>RYK012: says who may call an endpoint. Asking for a signed-in caller is offered first.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class AccessCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ["RYK012"];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var type = root?.FindNode(context.Span).FirstAncestorOrSelf<ClassDeclarationSyntax>();
        var names = type?.AttributeLists.SelectMany(list => list.Attributes).Select(Name).ToList();
        if (root is null || type is null || names is null
            || type.AttributeLists.FirstOrDefault(list => list.Attributes.Any(attribute => Name(attribute) == "Feature")) is not { } feature
            // The rule also reports an endpoint that has both. Which one is wrong is for its author to say.
            || names.Contains("Public"))
        {
            return;
        }

        Offer("Require<SignedIn>", "global::Ryoiki.Require<global::Ryoiki.SignedIn>");
        Offer("Public", "global::Ryoiki.Public");

        void Offer(string title, string attribute)
        {
            var added = SyntaxFactory.Attribute(SyntaxFactory.ParseName(attribute)).WithAdditionalAnnotations(Simplifier.Annotation);
            var list = feature.AddAttributes(added).WithAdditionalAnnotations(Formatter.Annotation);
            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Add [{title}]",
                    _ => Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(feature, list))),
                    title),
                context.Diagnostics);
        }
    }

    private static string Name(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right,
            AliasQualifiedNameSyntax alias => alias.Name,
            var simple => (SimpleNameSyntax)simple,
        };
        var text = name.Identifier.ValueText;
        return text.EndsWith("Attribute", System.StringComparison.Ordinal) ? text.Substring(0, text.Length - "Attribute".Length) : text;
    }
}
