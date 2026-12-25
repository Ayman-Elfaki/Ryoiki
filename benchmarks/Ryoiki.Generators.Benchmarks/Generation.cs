using BenchmarkDotNet.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ryoiki.Generators.Benchmarks;

/// <summary>What a build waits for once, and an editor after each key.</summary>
public class Generation
{
    private CSharpCompilation _compilation = null!;
    private CSharpCompilation _unrelated = null!;
    private CSharpCompilation _related = null!;
    private GeneratorDriver _driver = null!;

    [Params("module", "host")]
    public string Project { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _compilation = Project == "module" ? Samples.Large : Samples.Host();
        _driver = Driver().RunGenerators(_compilation);
        _unrelated = _compilation.AddSyntaxTrees(Samples.Parse("internal static class Unrelated { static int Answer() => 42; }", "Unrelated.cs"));

        // The file of the first aggregate. A host has none, so there another plain one changes.
        var file = _compilation.SyntaxTrees[2];
        _related = _compilation.ReplaceSyntaxTree(file, Samples.Parse(file.ToString().Replace("int Amount", "long Amount").Replace("_total", "_sum"), file.FilePath));
        if (_driver.GetRunResult().GeneratedTrees.Length == 0)
        {
            throw new InvalidOperationException("Nothing was generated.");
        }
    }

    /// <summary>A compilation remembers what it has found out, so each run gets a new one.</summary>
    [Benchmark]
    public GeneratorDriver First() => Driver().RunGenerators(_compilation.Clone());

    [Benchmark]
    public GeneratorDriver After_unrelated_edit() => _driver.RunGenerators(_unrelated.Clone());

    [Benchmark]
    public GeneratorDriver After_related_edit() => _driver.RunGenerators(_related.Clone());

    private static GeneratorDriver Driver() =>
        CSharpGeneratorDriver.Create([new RyoikiGenerator().AsSourceGenerator()], parseOptions: Samples.Parsing);
}
