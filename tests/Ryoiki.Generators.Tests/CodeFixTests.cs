using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Ryoiki.CodeFixes;

namespace Ryoiki.Generators.Tests;

/// <summary>Every offered fix must lead to code that compiles.</summary>
public sealed class CodeFixTests
{
    private const string Fixed = "static CartId Good() => CartId.New();";

    [Theory]
    [InlineData("static CartId Good() => default;")]
    [InlineData("static CartId Good() => default(CartId);")]
    [InlineData("static CartId Good() => new();")]
    [InlineData("static CartId Good() => new CartId();")]
    public async Task An_empty_id_becomes_a_new_one(string member)
    {
        var source = Sources.Everything + $"\nstatic class Use {{ {member} }}";
        Assert.Equal(["Use CartId.New()"], (await Fixes(new IdCodeFix(), "RYK002", source)).Keys);
        await Leads(new IdCodeFix(), "RYK002", source, "Use CartId.New()", Fixed);
    }

    /// <summary>A default argument must be a constant, and nothing ever equals a new ID.</summary>
    [Theory]
    [InlineData("static void Bad(CartId id = default) { }")]
    [InlineData("static bool Bad(CartId id) => id == default;")]
    [InlineData("static bool Bad(CartId id) => (default(CartId)) != id;")]
    [InlineData("static bool Bad(CartId id) => id.Equals(new CartId());")]
    public async Task An_empty_id_that_a_new_one_cannot_replace_has_no_fix(string member) => Assert.Empty(
        await Fixes(new IdCodeFix(), "RYK002", Sources.Everything + $"\nstatic class Use {{ {member} }}"));

    [Theory]
    [InlineData("Add [Require<SignedIn>]", "[Feature(Verb.Post, \"/carts\"), Require<SignedIn>]")]
    [InlineData("Add [Public]", "[Feature(Verb.Post, \"/carts\"), Public]")]
    public Task An_endpoint_gets_its_access_rule(string title, string expected) => Leads(
        new AccessCodeFix(), "RYK012", Sources.Everything.Replace("\"/carts\"), Public]", "\"/carts\")]"), title, expected);

    [Fact]
    public async Task An_endpoint_with_contradicting_rules_has_no_fix() => Assert.Empty(await Fixes(
        new AccessCodeFix(), "RYK012", Sources.Everything.Replace("\"/carts\"), Public]", "\"/carts\"), Public, Require<SignedIn>]")));

    private static async Task Leads(CodeFixProvider provider, string id, string source, string title, string expected)
    {
        var changed = (await Fixes(provider, id, source))[title];
        Assert.Contains(expected, changed);
        Assert.Empty(await Compiler.Errors(changed));
    }

    /// <summary>The source after each fix that is offered for the one problem in it.</summary>
    private static async Task<Dictionary<string, string>> Fixes(CodeFixProvider provider, string id, string source)
    {
        var token = TestContext.Current.CancellationToken;
        var compilation = Compiler.Compile(source);
        var problem = Assert.Single(
            await Compiler.Generate(compilation).WithAnalyzers(Compiler.Analyzers).GetAnalyzerDiagnosticsAsync(token),
            diagnostic => diagnostic.Id == id);

        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Sample", LanguageNames.CSharp)
            .WithParseOptions(compilation.SyntaxTrees[0].Options)
            .WithCompilationOptions(compilation.Options)
            .WithMetadataReferences(compilation.References);
        project = project.AddDocument("Usings.cs", await compilation.SyntaxTrees[0].GetTextAsync(token)).Project;
        var document = project.AddDocument("Source.cs", source);

        var actions = new List<CodeAction>();
        var tree = (await document.GetSyntaxTreeAsync(token))!;
        await provider.RegisterCodeFixesAsync(new CodeFixContext(
            document, Diagnostic.Create(problem.Descriptor, Location.Create(tree, problem.Location.SourceSpan)),
            (action, _) => actions.Add(action), token));

        var results = new Dictionary<string, string>();
        foreach (var action in actions)
        {
            var operation = Assert.IsType<ApplyChangesOperation>(Assert.Single(await action.GetOperationsAsync(token)));
            var changed = operation.ChangedSolution.GetDocument(document.Id)!;

            // What an editor does with the annotated parts.
            changed = await Simplifier.ReduceAsync(changed, cancellationToken: token);
            changed = await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: token);
            results.Add(action.Title, (await changed.GetTextAsync(token)).ToString());
        }

        return results;
    }
}
