using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Ryoiki.Generators.Analyzers;

namespace Ryoiki.Generators.Benchmarks;

/// <summary>Each analyzer over the whole module. Compare with <c>None</c>, which only makes the compiler do what they all need.</summary>
public class Analysis
{
    private Compilation _compilation = null!;

    [Params("None", "Construction", "Domain", "Application", "Specification")]
    public string Analyzer { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        CSharpGeneratorDriver.Create([new RyoikiGenerator().AsSourceGenerator()], parseOptions: Samples.Parsing)
            .RunGeneratorsAndUpdateCompilation(Samples.Large, out _compilation, out _);
        if (Run().GetAwaiter().GetResult() is not [] and var problems)
        {
            throw new InvalidOperationException($"{problems[0]}");
        }
    }

    [Benchmark]
    public Task<ImmutableArray<Diagnostic>> Run() => _compilation.Clone().WithAnalyzers([Analyzer switch
    {
        "Construction" => new ConstructionAnalyzer(),
        "Domain" => new DomainAnalyzer(),
        "Application" => new ApplicationAnalyzer(),
        "Specification" => new SpecificationAnalyzer(),
        _ => new Nothing(),
    }]).GetAnalyzerDiagnosticsAsync();

#pragma warning disable RS1001, RS1036 // It is never loaded by a compiler.
    private sealed class Nothing : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            [new("NONE", "Nothing", "Nothing", "Nothing", DiagnosticSeverity.Warning, isEnabledByDefault: true)];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(static _ => { }, OperationKind.ObjectCreation, OperationKind.Invocation, OperationKind.PropertyReference);
            context.RegisterSymbolAction(static _ => { }, SymbolKind.NamedType);
        }
    }
#pragma warning restore RS1001, RS1036
}
