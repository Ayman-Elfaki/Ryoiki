using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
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

    /// <summary>
    /// Names that must be unique among everything on one host. Two in the same module are reported there. Events may be
    /// declared in any assembly that uses Ryoiki, because contracts are not modules.
    /// </summary>
    public static IEnumerable<string> Problems(Compilation compilation, CancellationToken cancellationToken)
    {
        var names = new List<(string Name, INamedTypeSymbol Type)>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Where(UsesRyoiki).Prepend(compilation.Assembly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            names.AddRange(Types(assembly.GlobalNamespace).SelectMany(Names));
        }

        return names.GroupBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(same => (same.Key, Types: same.GroupBy(entry => entry.Type.ContainingAssembly.Name).Select(assembly => assembly.First().Type).ToList()))
            .Where(same => same.Types.Count > 1)
            .OrderBy(same => same.Key, StringComparer.Ordinal)
            .Select(same => $"This host has more than one {same.Key}: {string.Join(" and ", same.Types.Select(type => $"{type.Name} in {type.ContainingAssembly.Name}"))}. One would get what belongs to the other, so rename one of them");
    }

    private static IEnumerable<(string Name, INamedTypeSymbol Type)> Names(INamedTypeSymbol type)
    {
        if (type.Attribute("ModuleAttribute") is { ConstructorArguments: [{ Value: string module }] })
        {
            yield return ($"module named {module}", type);
        }

        if (type.Attribute("EventAttribute") is { ConstructorArguments: [{ Value: string name }] } @event)
        {
            yield return ($"event named {name} in version {DomainParser.Version(@event)}", type);
        }

        if (type.Attribute("FeatureAttribute") is { ConstructorArguments: [{ Value: int verb }, { Value: string route }] } feature)
        {
            yield return ($"endpoint at {HandlerParser.Verb(verb)} {HandlerParser.RouteShape(HandlerParser.Prefix(feature.Named<ITypeSymbol>("Group")) + route)}", type);
        }
    }

    private static bool UsesRyoiki(IAssemblySymbol assembly) =>
        assembly.Modules.Any(module => module.ReferencedAssemblies.Any(reference => reference.Name == "Ryoiki"));

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol parent) => parent.GetMembers()
        .SelectMany(member => member switch
        {
            INamespaceSymbol inner => Types(inner),
            INamedTypeSymbol type => Types(type).Prepend(type),
            _ => [],
        });

    private static bool HasMethod(INamedTypeSymbol type, string name) => type.GetMembers(name).OfType<IMethodSymbol>().Any(method =>
        method is { IsStatic: true, DeclaredAccessibility: Accessibility.Public, Parameters.Length: 1 });
}
