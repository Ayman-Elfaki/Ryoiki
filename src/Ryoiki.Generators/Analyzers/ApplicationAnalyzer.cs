using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Ryoiki.Generators.Emitting;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Parsing;
using Ryoiki.Generators.Support;
using IPropertyReferenceOperation = Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation;

namespace Ryoiki.Generators.Analyzers;

/// <summary>RYK007, RYK009, RYK010 and RYK012, and RYK008 for table names: modules and handlers. Handlers are checked by the generator's own parser.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApplicationAnalyzer : DiagnosticAnalyzer
{
    private static readonly string[] ModuleContent =
        ["AggregateAttribute", "WorkflowAttribute", "FeatureAttribute", "JobAttribute", "OnAttribute"];

    /// <summary>What gets code of its own, but is not used by the rest of the generated code.</summary>
    private static readonly string[] Extended = ["IdAttribute", "ValueAttribute`1", "EventAttribute", "EntityAttribute", "SpecificationAttribute"];

    /// <summary>What the module's generated code calls or creates, so it must be able to name it.</summary>
    internal static readonly ImmutableHashSet<string> Used = [.. ModuleContent, "ModuleAttribute", "ServiceAttribute"];

    /// <summary>The tables of the queues, which ModuleDbContext configures.</summary>
    private static readonly string[] ModuleTables = ["table outbox", "table jobs", "table inbox", "table work_keys", "table work_locks", "table work_limits", "table work_schedules"];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Rules.ModuleBoundary, Rules.ModuleShape, Rules.StorageNames, Rules.Handler, Rules.HandlerNames, Rules.Access];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var found = new Found(start.Compilation);
            start.RegisterSymbolAction(symbol => Analyze(symbol, found), SymbolKind.NamedType);
            start.RegisterOperationAction(ReadByCached, OperationKind.PropertyReference);
            start.RegisterCompilationEndAction(end => Finish(end, found));
        });
    }

    /// <summary>
    /// A cached feature that reads from a table names its aggregate. The generator cannot say so, because it writes <c>Reads</c> itself.
    /// </summary>
    private static void ReadByCached(OperationAnalysisContext context)
    {
        if (((IPropertyReferenceOperation)context.Operation).Property is not
            {
                Type: INamedTypeSymbol { Name: "IQueryable", TypeArguments: [INamedTypeSymbol row] },
                ContainingType: { Name: "Reads", ContainingType: { } database },
            } || !database.IsModuleDatabase())
        {
            return;
        }

        for (var feature = context.ContainingSymbol.ContainingType; feature is not null; feature = feature.ContainingType)
        {
            if (feature.Attribute("CachedAttribute") is not { ConstructorArguments: [_, { Kind: TypedConstantKind.Array } named] })
            {
                continue;
            }

            var table = $"class {row.ToDisplayString()}";
            if (!named.Values.Select(value => value.Value).OfType<INamedTypeSymbol>()
                .Any(aggregate => DomainParser.Aggregate(aggregate) is { } model && PersistenceEmitter.Names(model).Contains(table)))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rules.Handler, context.Operation.Syntax.GetLocation(),
                    $"{feature.Name} is [Cached] and reads {context.Operation.Syntax}, but does not name the aggregate it belongs to, so a change of it would go unnoticed. Add it to the attribute"));
            }

            return;
        }
    }

    private static void Analyze(SymbolAnalysisContext context, Found found)
    {
        var type = (INamedTypeSymbol)context.Symbol;

        // A static service is only a label for a part of the domain.
        var isUsed = Used.Any(type.Has) && !(type.IsStatic && type.Has("ServiceAttribute"));
        if ((isUsed || Extended.Any(type.Has)) && type.Unnameable(isUsed) is { } unnameable)
        {
            Report(type, $"{type.Name} {unnameable}");
            return;
        }

        if (type is { IsAbstract: true, IsStatic: false } && type.Has("ServiceAttribute"))
        {
            Report(type, $"{type.Name} is abstract, so it cannot be created as a service. Put [Service] on the classes deriving from it");
        }

        if (RowConfiguration.Misfit(type) is { } misfitting)
        {
            Report(type, $"{type.Name} {misfitting}");
        }

        if (type.BaseType?.IsAggregate() == true && type.Name.IsKeyword())
        {
            Report(type, $"The state {type.Name} is named like a keyword of C#, which generated code cannot use. Choose another name");
        }

        if (type.Has("ModuleAttribute"))
        {
            found.Modules.Add(type);
            HandlerParser.Behaviors(type, Report);
            HandlerParser.ModulePolicies(type, Report);
            if (type.Has("PublicAttribute"))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rules.Access, type.Locations.FirstOrDefault(),
                    $"{type.Name} is a module, so [Public] would open everything that is ever added to it. Put it on each feature that anyone may call"));
            }
        }

        if (type.Has("FeatureGroupAttribute"))
        {
            HandlerParser.GroupPolicies(type, Report);
            if (type.Has("PublicAttribute"))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rules.Access, type.Locations.FirstOrDefault(),
                    $"{type.Name} is a group, so [Public] would open everything that is ever added to it. Put it on each feature that anyone may call"));
            }
        }

        if (type.IsModuleDatabase())
        {
            found.Databases.Add(type);
        }

        if (type.IsModuleDatabase() || ModuleContent.Any(type.Has))
        {
            found.Content.Add(type);
        }

        if (type.Has("CachedAttribute") && !type.Has("FeatureAttribute"))
        {
            Report(type, $"{type.Name} is [Cached], but only a feature has a response to keep");
        }

        var parser = new HandlerParser(type, context.Compilation, Report);
        var handler =
            type.Attribute("FeatureAttribute") is { } feature ? parser.Feature(feature)
            : type.Has("OnAttribute") ? parser.Event()
            : type.Attribute("JobAttribute") is { } job ? parser.Job(job)
            : null;
        if (handler is { Outcome: Outcome.Decision or Outcome.Decisions } or { Kind: HandlerKind.Job } or { GaveUp: not null } or { Feature: { Retries: > 0 } or { KeepTicks: > 0 } or { Cached: not null } }
            || handler?.Arguments.Any(argument =>
                argument.Load is not null || argument.Kind is ArgumentKind.JobScheduler or ArgumentKind.UnitOfWork) == true)
        {
            found.Stored.Add(type);
        }

        if (handler is not null and not { Feature.Reads: true } && CalledFeature(type) is { } called)
        {
            found.Nested.Add((type, called));
        }

        if (type.Has("WorkflowAttribute"))
        {
            HandlerParser.Behaviors(type, Report);
        }

        foreach (var wrapped in parser.Wrapped is { } handled ? [handled] : type.Has("WorkflowAttribute") ? WorkflowParser.Wrapped(type, context.Compilation) : [])
        {
            found.Wrapped.Add(wrapped);
            if (BehaviorFit.Problems(type, wrapped, context.Compilation).FirstOrDefault() is { } misfit)
            {
                Report(type, $"{type.Name} {misfit}");
                break;
            }
        }

        foreach (var traced in type.TypeKind is TypeKind.Class or TypeKind.Struct ? DomainParser.TracedProperties(type) : [])
        {
            if (!type.Has("EventAttribute") && !IsMessage(type))
            {
                Report(traced, $"{type.Name}.{traced.Name} is [Traced], but only events and the Command, Query or Args of a handler are traced");
            }
            else if (!DomainParser.IsTraceable(traced.Type))
            {
                Report(traced, $"{type.Name}.{traced.Name} is [Traced], but a trace only holds short texts. It must be an ID, a [Value], an enum or a simple type such as a string or a number");
            }
        }

        foreach (var secret in type.TypeKind is TypeKind.Class or TypeKind.Struct ? DomainParser.Marked(type, "SecretAttribute") : [])
        {
            var name = $"{type.Name}.{secret.Name}";
            var key = type.Attribute("EventAttribute") ?? (type.Name == "Args" ? type.ContainingType?.Attribute("JobAttribute") : null);
            if (!type.Has("EventAttribute") && !(IsMessage(type) && type.Name == "Args"))
            {
                Report(secret, $"{name} is a [Secret], but only events and the Args of a job are kept in the database, so only their own properties can be one");
            }
            else if (DomainParser.TracedProperties(type).Any(traced => SymbolEqualityComparer.Default.Equals(traced, secret)))
            {
                Report(secret, $"{name} is both a [Secret] and [Traced], but whoever sees the traces could read it");
            }
            else if (key?.Named<string>("Key") == secret.Name)
            {
                Report(secret, $"{name} is a [Secret], but also the Key, which stays in the database");
            }
        }

        foreach (var name in type.TypeKind is TypeKind.Class or TypeKind.Struct && !(IsMessage(type) && type.Name != "Args")
            ? new[] { "HeaderAttribute", "CookieAttribute", "RawBodyAttribute" } : [])
        {
            foreach (var match in DomainParser.Marked(type, name))
            {
                Report(match, $"{type.Name}.{match.Name} has a [{name.Replace("Attribute", "")}], but only the Command or Query of a feature is read from a request");
            }
        }

        // These names identify work in the database, so two of the same would silently pass for one.
        if (handler?.Kind == HandlerKind.Event || type.Has("WorkflowAttribute"))
        {
            found.Names.Add(($"event handler named {type.Name}", type));
        }
        else if (handler?.Kind == HandlerKind.Job)
        {
            found.Names.Add(($"job named {handler.Job!.Name}", type));
        }
        else if (handler?.Feature?.Route is not null)
        {
            found.Names.Add(($"endpoint named {type.Name}", type));
            found.Names.Add(($"endpoint at {handler.Feature.Verb} {HandlerParser.RouteShape(handler.Feature.Group?.Prefix + handler.Feature.Route)}", type));
            Access(context, type, handler.Feature.Group?.Policies is { Count: > 0 }, found);
        }

        if (type.Attribute("EventAttribute") is { } @event)
        {
            found.Names.Add(($"event named {@event.ConstructorArguments[0].Value} in version {DomainParser.Version(@event)}", type));
            if (@event.Named<string>("Key") is { } key && DomainParser.EventKey(type, @event) is null)
            {
                Report(type, type.PublicProperties().Any(property => property.Name == key)
                    ? $"{type.Name} cannot use '{key}' as its Key. {DomainParser.KeyTypes}"
                    : $"{type.Name} has the Key '{key}', but no such property. Use nameof(…)");
            }
        }

        if (type.IsAggregate() && DomainParser.Aggregate(type) is { } aggregate)
        {
            foreach (var name in PersistenceEmitter.Names(aggregate))
            {
                found.Tables.Add((name, type));
            }
        }

        if ((type.Has("OnErrorAttribute") || type.Has("OnErrorAttribute`1"))
            && !(type.Has("OnAttribute") || type.Has("JobAttribute") || type.Has("WorkflowAttribute")))
        {
            Report(type, $"{type.Name} has an [OnError], but that is for event handlers, jobs and workflows. {(type.Has("FeatureAttribute") ? "A feature answers its caller, who decides what to do" : "Nothing would ever ask it here")}");
        }

        if ((type.Has("FeatureAttribute") || type.Has("WorkflowAttribute")) && type.GetMembers("GaveUp").OfType<IMethodSymbol>()
            .FirstOrDefault(method => method.Parameters.Any(parameter => parameter.Type.IsRyoiki("Failure"))) is { } unheard)
        {
            Report(unheard, $"{type.Name} has a GaveUp, but only event handlers and jobs can give up. {(type.Has("FeatureAttribute") ? "The caller of a feature gets its error" : "A workflow hears of others that did with an [On] method for their event")}");
        }

        if (type.Attribute("OnAttribute")?.NamedArguments.FirstOrDefault(argument => argument.Key != "EveryHost") is { Key: not null } option)
        {
            Report(type, $"{type.Name} sets {option.Key} in its [On], but that is for the methods of a workflow. An event handler of its own runs once for each event, right away");
        }

        if (type.Has("WorkflowAttribute"))
        {
            HandlerParser.FailureRules(type, Report);
            WorkflowParser.Retention(type, Report);
            found.Stored.Add(type);
            if (type.IdType() is { } id)
            {
                _ = WorkflowParser.Handlers(type, id, Report).Count();
            }
        }

        void Report(ISymbol symbol, string message) => context.ReportDiagnostic(
            Diagnostic.Create(Rules.Handler, symbol.Locations.FirstOrDefault(), message));
    }

    private static bool IsMessage(INamedTypeSymbol type) => type.ContainingType is { } handler
        && ((type.Name is "Command" or "Query" && handler.Has("FeatureAttribute")) || (type.Name == "Args" && handler.Has("JobAttribute")));

    /// <summary>A feature that commits and that this handler gets injected. Its <c>Handler</c> is generated, so only the analyzer sees it.</summary>
    private static INamedTypeSymbol? CalledFeature(INamedTypeSymbol type) => type.GetMembers("Handle").Concat(type.GetMembers("Validate")).OfType<IMethodSymbol>()
        .SelectMany(method => method.Parameters)
        .Select(parameter => parameter.Type is { Name: "Handler" } ? parameter.Type.ContainingType : null)
        .FirstOrDefault(feature => feature?.Attribute("FeatureAttribute") is { } attribute && !HandlerParser.Reads(feature, attribute));

    /// <summary>A forgotten policy looks like any other feature, so leaving an endpoint open has to be said.</summary>
    private static void Access(SymbolAnalysisContext context, INamedTypeSymbol type, bool groupRequires, Found found)
    {
        var problem = (type.Has("PublicAttribute"), type.Has("RequireAttribute`1")) switch
        {
            (false, false) when !groupRequires && !found.ModuleRequires.Value => $"Anyone could call {type.Name}. Add [Require<SignedIn>] or another policy, or [Public] if that is intended",
            (true, true) => $"{type.Name} is [Public] but also requires a policy. Remove one of them",
            (true, _) when type.GetMembers("Handle").Prepend(type).SelectMany(member => member.GetAttributes()).FirstOrDefault(IsAuthorization) is { } authorization =>
                $"{type.Name} is [Public], so ASP.NET Core would let everyone in despite its [{authorization.AttributeClass!.Name.Replace("Attribute", "")}]. Replace [Public] with [Require<SignedIn>] or another policy",
            _ => null,
        };
        if (problem is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(Rules.Access, type.Locations.FirstOrDefault(), problem));
        }
    }

    private static bool IsAuthorization(AttributeData attribute) => attribute.AttributeClass?.AllInterfaces.Any(contract =>
        contract.ToDisplayString() is "Microsoft.AspNetCore.Authorization.IAuthorizeData"
            or "Microsoft.AspNetCore.Authorization.IAuthorizationRequirementData") == true;

    private static void Finish(CompilationAnalysisContext context, Found found)
    {
        var modules = InOrder(found.Modules);
        foreach (var extra in modules.Skip(1))
        {
            Report(Rules.ModuleShape, extra, $"This assembly already contains the module {modules[0].Name}. Give {extra.Name} its own assembly");
        }

        foreach (var extra in InOrder(found.Databases).Skip(1))
        {
            Report(Rules.ModuleShape, extra, "A module has one database class. Remove this one");
        }

        foreach (var same in found.Names.GroupBy(entry => entry.Name).Where(same => same.Count() > 1))
        {
            foreach (var extra in InOrder(same.Select(entry => entry.Type)).Skip(1))
            {
                Report(Rules.HandlerNames, extra, $"This module already has another {same.Key}. Names identify work and endpoints, so they must be unique");
            }
        }

        foreach (var same in found.Databases.IsEmpty ? [] : found.Tables.GroupBy(entry => entry.Name))
        {
            var types = InOrder(same.Select(entry => entry.Type));
            foreach (var extra in types.Skip(ModuleTables.Contains(same.Key) ? 0 : 1))
            {
                Report(Rules.StorageNames, extra, $"{extra.Name} would be stored in the {same.Key}, which {(ModuleTables.Contains(same.Key) ? "every module has for its own work" : $"{types[0].Name} also needs")}. Choose another name");
            }
        }

        if (modules.Count == 0 && InOrder(found.Content).FirstOrDefault() is { } orphan)
        {
            Report(Rules.ModuleShape, orphan, $"{orphan.Name} needs a module. Add [Module(\"name\")] public static partial class to this assembly");
        }

        if (modules.Count > 0 && found.Databases.IsEmpty && InOrder(found.Stored).FirstOrDefault() is { } stored)
        {
            Report(Rules.ModuleShape, stored, $"{stored.Name} needs a database for its aggregates or jobs, but {modules[0].Name} has no class deriving from ModuleDbContext");
        }

        // Those of the module are around everything in it that they are for.
        foreach (var same in modules.Count == 0 ? [] : found.Wrapped.GroupBy(wrapped => wrapped.Type, SymbolEqualityComparer.Default))
        {
            foreach (var problem in same.SelectMany(wrapped => BehaviorFit.Problems(modules[0], wrapped, context.Compilation)).Distinct())
            {
                Report(Rules.HandlerNames, same.Key!, $"{same.Key!.Name} {problem}");
            }
        }

        // Without a database nothing is committed, so nothing can be lost.
        foreach (var (outer, inner) in found.Databases.IsEmpty ? [] : found.Nested)
        {
            Report(Rules.HandlerNames, outer, $"{outer.Name} calls the feature {inner.Name}, which would commit on its own in the middle of this one. Return a tuple of decisions, or raise an event");
        }

        if (context.Compilation.Assembly.Attribute("RyoikiHostAttribute") is { } host)
        {
            foreach (var problem in HostParser.Problems(context.Compilation, context.CancellationToken))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Rules.ModuleShape, host.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation(), problem));
            }

            return;
        }

        if (modules.Count == 0)
        {
            return;
        }

        foreach (var assembly in context.Compilation.SourceModule.ReferencedAssemblySymbols)
        {
            if (assembly.GetAttributes().Any(attribute => attribute.AttributeClass.IsRyoiki("ModuleContributionAttribute")
                && attribute.ConstructorArguments[0].Value is INamedTypeSymbol contribution && contribution.Has("ModuleAttribute")))
            {
                Report(Rules.ModuleBoundary, modules[0], $"{modules[0].Name} references the module {assembly.Name}. Reference its contracts instead");
            }
        }

        void Report(DiagnosticDescriptor rule, ISymbol symbol, string message) =>
            context.ReportDiagnostic(Diagnostic.Create(rule, symbol.Locations.FirstOrDefault(), message));
    }

    private static List<INamedTypeSymbol> InOrder(IEnumerable<INamedTypeSymbol> types) =>
        types.OrderBy(type => type.FullName(), StringComparer.Ordinal).ToList();

    private sealed class Found(Compilation compilation)
    {
        /// <summary>Whether a policy on the module covers every endpoint. Only asked for the first one that has none itself.</summary>
        public Lazy<bool> ModuleRequires { get; } = new(() => Types(compilation.Assembly.GlobalNamespace)
            .Any(type => type.Has("ModuleAttribute") && type.Has("RequireAttribute`1")));

        public ConcurrentBag<INamedTypeSymbol> Modules { get; } = [];

        public ConcurrentBag<INamedTypeSymbol> Databases { get; } = [];

        public ConcurrentBag<INamedTypeSymbol> Content { get; } = [];

        public ConcurrentBag<INamedTypeSymbol> Stored { get; } = [];

        public ConcurrentBag<Wrapped> Wrapped { get; } = [];

        public ConcurrentBag<(string Name, INamedTypeSymbol Type)> Names { get; } = [];

        public ConcurrentBag<(string Name, INamedTypeSymbol Type)> Tables { get; } = [];

        public ConcurrentBag<(INamedTypeSymbol Outer, INamedTypeSymbol Inner)> Nested { get; } = [];

        private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol container) => container.GetMembers()
            .SelectMany(member => member switch
            {
                INamespaceSymbol nested => Types(nested),
                INamedTypeSymbol type => Types(type).Prepend(type),
                _ => [],
            });
    }
}
