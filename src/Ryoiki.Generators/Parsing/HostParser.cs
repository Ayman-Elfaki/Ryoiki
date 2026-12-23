using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

internal static class HostParser
{
    /// <summary>Finds the contributions of referenced assemblies, whose generated code is already compiled.</summary>
    public static HostModel? Parse(Compilation compilation, ImmutableArray<ModuleModel> own)
    {
        if (!compilation.Assembly.Has("RyoikiHostAttribute"))
        {
            return null;
        }

        var hasAspNetCore = compilation.GetTypeByMetadataName("Ryoiki.AspNetCore.FeatureEndpoints") is not null;
        var referenced = compilation.SourceModule.ReferencedAssemblySymbols
            .SelectMany(assembly => assembly.GetAttributes())
            .Where(attribute => attribute.AttributeClass.IsRyoiki("ModuleContributionAttribute"))
            .Select(attribute => attribute.ConstructorArguments[0].Value)
            .OfType<INamedTypeSymbol>()
            .Select(type => new ContributionModel(type.FullName(), HasMethod(type, "ConfigureServices"), HasMethod(type, "MapEndpoints")));

        // A module declared in the host itself is still being generated, so it is taken from its model.
        return new HostModel(
            hasAspNetCore,
            referenced.Concat(own.Select(module => new ContributionModel(module.Type.FullName, true, hasAspNetCore)))
                .OrderBy(contribution => contribution.Type, StringComparer.Ordinal).ToEquatable());
    }

    private static bool HasMethod(INamedTypeSymbol type, string name) => type.GetMembers(name).OfType<IMethodSymbol>().Any(method =>
        method is { IsStatic: true, DeclaredAccessibility: Accessibility.Public, Parameters.Length: 1 });
}
