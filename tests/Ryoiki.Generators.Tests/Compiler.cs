using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Ryoiki.Generators.Analyzers;

namespace Ryoiki.Generators.Tests;

/// <summary>Compiles sources the way a project using Ryoiki would: with its generator, analyzers and exhaustiveness errors.</summary>
internal static class Compiler
{
    private static readonly CSharpParseOptions Parsing = new(LanguageVersion.Latest);

    private static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !Path.GetFileName(path).StartsWith("Ryoiki.Generators", StringComparison.Ordinal))
            .Select(path => MetadataReference.CreateFromFile(path))];

    public static readonly ImmutableArray<DiagnosticAnalyzer> Analyzers =
        [new ConstructionAnalyzer(), new DomainAnalyzer(), new ApplicationAnalyzer(), new SpecificationAnalyzer()];

    /// <summary>Found from the output folder, because a CI build does not keep the real paths of sources.</summary>
    public static string Repository { get; } = FindRepository();

    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Linq.Expressions;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.EntityFrameworkCore;
        global using Ryoiki;
        global using Ryoiki.EntityFrameworkCore;
        """;

    public static CSharpCompilation Compile(string source, string name = "Sample", params IEnumerable<MetadataReference> more) =>
        CSharpCompilation.Create(
            name,
            [Parse(Usings, "Usings.cs"), Parse(source, "Source.cs")],
            References.AddRange(more),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
                {
                    ["CS8509"] = ReportDiagnostic.Error,
                    ["CS8655"] = ReportDiagnostic.Error,
                }));

    private static string FindRepository()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Ryoiki.slnx")))
        {
            folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("The tests must run inside the repository.");
        }

        return folder;
    }

    public static SyntaxTree Parse(string source, string path) => CSharpSyntaxTree.ParseText(source, Parsing, path);

    public static GeneratorDriver Driver() => CSharpGeneratorDriver.Create(
        [new RyoikiGenerator().AsSourceGenerator()],
        parseOptions: Parsing,
        driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    public static Compilation Generate(CSharpCompilation compilation)
    {
        Driver().RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var problems);
        Assert.Empty(problems);
        return generated;
    }

    /// <summary>Every error, as "ID: message".</summary>
    public static async Task<IReadOnlyList<string>> Errors(CSharpCompilation compilation)
    {
        var generated = Generate(compilation);
        var analyzed = await generated.WithAnalyzers(Analyzers).GetAnalyzerDiagnosticsAsync();
        return [.. generated.GetDiagnostics().Concat(analyzed)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => $"{diagnostic.Id}: {diagnostic.GetMessage()} ({diagnostic.Location.GetLineSpan()})")
            .Distinct().Order(StringComparer.Ordinal)];
    }

    public static Task<IReadOnlyList<string>> Errors(string source) => Errors(Compile(source));
}
