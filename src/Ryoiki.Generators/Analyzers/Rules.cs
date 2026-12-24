using Microsoft.CodeAnalysis;

namespace Ryoiki.Generators.Analyzers;

/// <summary>Every diagnostic, each explained in docs/diagnostics.md.</summary>
internal static class Rules
{
    public static readonly DiagnosticDescriptor Construction = Rule("RYK001", "Only the domain creates domain state");
    public static readonly DiagnosticDescriptor DefaultId = Rule("RYK002", "An ID is never default");
    public static readonly DiagnosticDescriptor Shape = Rule("RYK003", "Aggregates are closed and their states are sealed");
    public static readonly DiagnosticDescriptor Mutable = Rule("RYK004", "Domain types are immutable");
    public static readonly DiagnosticDescriptor Transitions = Rule("RYK005", "Every state is reachable through decisions");
    public static readonly DiagnosticDescriptor Writes = Rule("RYK006", "Only generated code writes rows");
    public static readonly DiagnosticDescriptor ModuleBoundary = Rule("RYK007", "Modules only see each other's contracts", atEnd: true);
    public static readonly DiagnosticDescriptor Storage = Rule("RYK008", "Every property has one way to be stored");
    public static readonly DiagnosticDescriptor StorageNames = Rule("RYK008", "Every property has one way to be stored", atEnd: true);
    public static readonly DiagnosticDescriptor ModuleShape = Rule("RYK009", "One module and one database per assembly", atEnd: true);
    public static readonly DiagnosticDescriptor Handler = Rule("RYK010", "Handlers have a shape that can be wired up");
    public static readonly DiagnosticDescriptor HandlerNames = Rule("RYK010", "Handlers have a shape that can be wired up", atEnd: true);
    public static readonly DiagnosticDescriptor Translation = Rule("RYK011", "Specifications can become SQL");
    public static readonly DiagnosticDescriptor Access = Rule("RYK012", "Every endpoint says who may call it");
    public static readonly DiagnosticDescriptor Value = Rule("RYK013", "The rules of a value make sense for its type");
    public static readonly DiagnosticDescriptor Ignored = Rule("RYK014", "A decision is not ignored");

    /// <param name="atEnd">Whether it is found only by looking at the whole compilation, which editors do not do while typing.</param>
    private static DiagnosticDescriptor Rule(string id, string title, bool atEnd = false) =>
        new(
            id, title, "{0}", "Ryoiki", DiagnosticSeverity.Error, isEnabledByDefault: true, description: null,
            $"https://github.com/Ayman-Elfaki/Ryoiki/blob/main/docs/diagnostics.md#{id.ToLowerInvariant()}",
            atEnd ? [WellKnownDiagnosticTags.CompilationEnd] : []);
}
