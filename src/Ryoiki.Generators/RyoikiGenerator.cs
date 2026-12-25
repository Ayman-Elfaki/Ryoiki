using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Ryoiki.Generators.Analyzers;
using Ryoiki.Generators.Emitting;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Parsing;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators;

/// <summary>
/// Turns attributed declarations into plumbing. Each concern is its own pipeline of attribute, equatable model and
/// emitter. They live in one generator because a module file needs the models of all the others.
/// </summary>
[Generator]
public sealed class RyoikiGenerator : IIncrementalGenerator
{
    internal const string ModelStep = "RyoikiModel";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        Each(context, Find(context, "Id", static (type, _, _) => new IdModel(type.Declaration())),
            static model => (model.Type.HintName("Id"), DomainEmitter.Id(model)));
        Each(context, Find(context, "Value`1", static (type, attribute, _) => DomainParser.Value(type, attribute)),
            static model => (model.Type.HintName("Value"), DomainEmitter.Value(model)));
        Each(context, Find(context, "Event", static (type, attribute, _) => DomainParser.Event(type, attribute)),
            static model => (model.Type.HintName("Event"), DomainEmitter.Event(model)));
        Each(context, Find(context, "Entity", static (type, _, _) => type.IdType() is null ? null : new EntityDeclaration(type.Declaration())),
            static model => (model.Type.HintName("Entity"), DomainEmitter.Entity(model)));
        Each(context, Find(context, "Specification", static (type, _, _) =>
                DomainParser.Target(type) is { } state ? new SpecificationModel(type.Declaration(), state.FullName()) : null),
            static model => (model.Type.HintName("Specification"), DomainEmitter.Specification(model)));

        var aggregates = Merge(
            Find(context, "Aggregate", static (type, _, _) => DomainParser.Aggregate(type)),
            Find(context, "Workflow", static (type, _, _) => DomainParser.Aggregate(type)));
        var handlers = Merge(
            Find(context, "Feature", static (type, attribute, compilation) => new HandlerParser(type, compilation, null).Feature(attribute)),
            Merge(
                Find(context, "On", static (type, _, compilation) => new HandlerParser(type, compilation, null).Event()),
                Find(context, "Job", static (type, attribute, compilation) => new HandlerParser(type, compilation, null).Job(attribute))));
        var services = Find(context, "Service", static (type, attribute, _) => Service(type, attribute)).Collect();
        var modules = Find(context, "Module", static (type, attribute, _) =>
            attribute.ConstructorArguments.FirstOrDefault().Value is string name
                && HandlerParser.Behaviors(type, null) is { } behaviors && HandlerParser.ModulePolicies(type, null) is { } policies
                ? new ModuleModel(type.Declaration(), name, behaviors.ToEquatable(), policies.ToEquatable())
                : null).Collect();
        var module = Module(context, modules);

        context.RegisterSourceOutput(aggregates.SelectMany(static (all, _) => all).Combine(module), static (output, pair) =>
        {
            var (model, module) = pair;
            Add(output, model.Type.HintName("Aggregate"), DomainEmitter.Aggregate(model));
            if (module.Database is null)
            {
                return;
            }

            Add(output, model.Type.HintName("Rows"), PersistenceEmitter.Rows(model));
            if (model.IsWorkflow)
            {
                Add(output, model.Type.HintName("Workflow"), HandlerEmitter.Workflow(model, module));
            }
        });

        context.RegisterSourceOutput(handlers.SelectMany(static (all, _) => all).Combine(module), static (output, pair) =>
            Add(output, pair.Left.Type.HintName("Handler"), HandlerEmitter.Emit(pair.Left, pair.Right)));

        // Only the database needs them. As a part of the module they would make every handler anew.
        var configurations = Configurations(context);
        var cached = handlers.Select(static (all, _) => all.SelectMany(handler => handler.Feature?.Cached?.Aggregates ?? default)
            .Distinct().OrderBy(name => name, StringComparer.Ordinal).ToEquatable()).WithTrackingName(ModelStep);
        context.RegisterSourceOutput(module.Combine(aggregates).Combine(configurations).Combine(cached), static (output, all) =>
        {
            var (((module, aggregates), configurations), cached) = all;
            if (module.Database is { } database)
            {
                Add(output, database.HintName("Database"), PersistenceEmitter.Database(database, module.Name, aggregates, configurations, cached));
            }
        });

        context.RegisterSourceOutput(
            modules.Combine(module).Combine(aggregates).Combine(handlers).Combine(services),
            static (output, all) =>
            {
                var ((((declared, module), aggregates), handlers), services) = all;
                if (declared is [var single, ..])
                {
                    Add(output, single.Type.HintName("Module"), ModuleEmitter.Module(single, module, aggregates, handlers, services));
                }
            });

        context.RegisterSourceOutput(context.CompilationProvider.Combine(modules).Select(static (pair, _) => HostParser.Parse(pair.Left, pair.Right)), static (output, host) =>
        {
            if (host is not null)
            {
                Add(output, "Ryoiki.Host.g.cs", ModuleEmitter.Host(host));
            }
        });
    }

    private static IncrementalValueProvider<ModuleContext> Module(
        IncrementalGeneratorInitializationContext context, IncrementalValueProvider<ImmutableArray<ModuleModel>> modules)
    {
        var databases = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (syntax, token) => syntax.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)syntax.Node, token) is INamedTypeSymbol type
                && type.IsModuleDatabase()
                    ? type.Declaration()
                    : null)
            .Where(static type => type is not null).Collect();
        var packages = context.CompilationProvider.Select(static (compilation, _) => (
            HasEf: compilation.GetTypeByMetadataName("Ryoiki.EntityFrameworkCore.ModuleDbContext") is not null,
            HasAsp: compilation.GetTypeByMetadataName("Ryoiki.AspNetCore.FeatureEndpoints") is not null));

        return modules.Combine(databases).Combine(packages).Select(static (all, _) =>
        {
            var ((modules, databases), (hasEf, hasAsp)) = all;
            var module = modules.FirstOrDefault();
            return new ModuleContext(
                module?.Name ?? "", module?.Type.FullName, module is null ? null : databases.FirstOrDefault(), hasEf, hasAsp,
                module?.Behaviors ?? default, module?.Policies ?? default);
        }).WithTrackingName(ModelStep);
    }

    /// <summary>The classes that configure rows, always in the same order.</summary>
    private static IncrementalValueProvider<EquatableArray<string>> Configurations(IncrementalGeneratorInitializationContext context) =>
        context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (syntax, token) => syntax.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)syntax.Node, token) is INamedTypeSymbol type
                ? RowConfiguration.Parse(type)
                : null)
            .Where(static name => name is not null).Collect()
            .Select(static (names, _) => names.Select(name => name!).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToEquatable())
            .WithTrackingName(ModelStep);

    private static ServiceModel? Service(INamedTypeSymbol type, AttributeData attribute) => type.IsStatic || type.IsAbstract
        ? null
        : new ServiceModel(
            type.FullName(),
            attribute.ConstructorArguments.FirstOrDefault().Value switch { 0 => "Singleton", 2 => "Transient", _ => "Scoped" },
            type.AllInterfaces.Where(contract => contract.ContainingNamespace?.ToDisplayString() is not "System")
                .Select(contract => contract.FullName()).ToEquatable());

    private static IncrementalValuesProvider<T> Find<T>(
        IncrementalGeneratorInitializationContext context, string attribute,
        Func<INamedTypeSymbol, AttributeData, Compilation, T?> parse) where T : class, IEquatable<T>
    {
        var parts = attribute.Split('`');
        var metadataName = $"{parts[0]}Attribute{(parts.Length > 1 ? "`" + parts[1] : "")}";
        var isUsed = ApplicationAnalyzer.Used.Contains(metadataName);
        return context.SyntaxProvider.ForAttributeWithMetadataName(
                $"Ryoiki.{metadataName}",
                static (node, _) => node is TypeDeclarationSyntax,
                (syntax, _) => syntax.TargetSymbol is INamedTypeSymbol type && type.Unnameable(isUsed) is null
                    ? parse(type, syntax.Attributes[0], syntax.SemanticModel.Compilation)
                    : null)
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .WithTrackingName(ModelStep);
    }

    private static IncrementalValueProvider<ImmutableArray<T>> Merge<T>(
        IncrementalValuesProvider<T> left, IncrementalValuesProvider<T> right) => Merge(left, right.Collect());

    private static IncrementalValueProvider<ImmutableArray<T>> Merge<T>(
        IncrementalValuesProvider<T> left, IncrementalValueProvider<ImmutableArray<T>> right) =>
        left.Collect().Combine(right).Select(static (pair, _) => pair.Left.AddRange(pair.Right));

    private static void Each<T>(
        IncrementalGeneratorInitializationContext context, IncrementalValuesProvider<T> models,
        Func<T, (string Hint, string Source)> emit) =>
        context.RegisterSourceOutput(models, (output, model) =>
        {
            var (hint, source) = emit(model);
            Add(output, hint, source);
        });

    private static void Add(SourceProductionContext output, string hint, string source) =>
        output.AddSource(hint.Replace("@", ""), SourceText.From(source, Encoding.UTF8));
}
