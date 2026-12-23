using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Ryoiki.Generators.Tests;

public sealed class GeneratorTests
{
    /// <summary>Set UPDATE_SNAPSHOTS=1 to accept the current output, then review the difference.</summary>
    [Fact]
    public async Task Output_matches_the_snapshots_and_compiles()
    {
        var compilation = Compiler.Compile(Sources.Everything);
        Assert.Empty(await Compiler.Errors(compilation));

        var actual = Compiler.Driver().RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().Results.Single().GeneratedSources
            .ToDictionary(source => source.HintName + ".txt", source => source.SourceText.ToString().ReplaceLineEndings("\n"));
        var folder = Path.Combine(Folder(), "Snapshots");
        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(folder);
            foreach (var stale in Directory.GetFiles(folder, "*.g.cs.txt").Where(path => !actual.ContainsKey(Path.GetFileName(path))))
            {
                File.Delete(stale);
            }

            foreach (var (name, text) in actual)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, name), text, TestContext.Current.CancellationToken);
            }
        }

        Assert.Equal(Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, text) in actual)
        {
            Assert.Equal((await File.ReadAllTextAsync(Path.Combine(folder, name), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"), text);
        }
    }

    [Fact]
    public void An_unrelated_edit_regenerates_nothing()
    {
        var compilation = Compiler.Compile(Sources.Everything);
        var driver = Compiler.Driver().RunGenerators(compilation, TestContext.Current.CancellationToken);
        var edited = compilation.AddSyntaxTrees(Compiler.Parse("internal static class Unrelated { static int Answer() => 42; }", "Unrelated.cs"));

        var result = driver.RunGenerators(edited, TestContext.Current.CancellationToken).GetRunResult().Results.Single();

        var models = result.TrackedSteps[RyoikiGenerator.ModelStep].SelectMany(step => step.Outputs).ToList();
        Assert.NotEmpty(models);
        Assert.All(models, output => Assert.True(IsReused(output.Reason), output.Reason.ToString()));
        Assert.All(
            result.TrackedOutputSteps.SelectMany(steps => steps.Value).SelectMany(step => step.Outputs),
            output => Assert.True(IsReused(output.Reason), output.Reason.ToString()));
    }

    [Fact]
    public async Task A_contracts_project_needs_no_module()
    {
        Assert.Empty(await Compiler.Errors("""
            namespace Contracts;
            [Id] public readonly partial record struct ThingId;
            [Value<string>] public sealed partial record Label;
            [Event("thing.made")] public sealed partial record ThingMade(ThingId ThingId, Label Label);
            """));
    }

    private static bool IsReused(IncrementalStepRunReason reason) =>
        reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged;

    private static string Folder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
