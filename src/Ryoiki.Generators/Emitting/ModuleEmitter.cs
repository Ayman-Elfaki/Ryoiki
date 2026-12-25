using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Emitting;

/// <summary>Emits a module's registrations, and the host's calls to every module.</summary>
internal static class ModuleEmitter
{
    private const string Ef = "global::Ryoiki.EntityFrameworkCore";

    public static string Module(
        ModuleModel module,
        ModuleContext context,
        ImmutableArray<AggregateModel> aggregates,
        ImmutableArray<HandlerModel> handlers,
        ImmutableArray<ServiceModel> services)
    {
        var name = module.Name.Literal();
        var code = new CodeWriter();
        code.Line("using Microsoft.Extensions.DependencyInjection;")
            .Line("using Microsoft.Extensions.DependencyInjection.Extensions;")
            .Line()
            .Line($"[assembly: global::Ryoiki.ModuleContribution(typeof({module.Type.FullName}))]")
            .Line();
        using (code.Type(module.Type))
        {
            code.Line("/// <summary>Registers everything this module contains. Called by the host.</summary>");
            using (code.Block("public static void ConfigureServices(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)"))
            {
                code.Line("services.TryAddSingleton(global::System.TimeProvider.System);");
                code.Line("services.TryAddScoped<global::Ryoiki.ICurrentUser, global::Ryoiki.AnonymousUser>();");
                code.Line("global::Ryoiki.WorkContext.AddTo(services);");
                if (context.Database is { } database)
                {
                    var queues = handlers.Select(handler => handler.Job?.Queue).OfType<string>().Distinct().OrderBy(queue => queue, StringComparer.Ordinal);
                    code.Line($"{Ef}.ModuleRegistration.AddModuleDatabase<{database.FullName}>({string.Join(", ", queues.Select(queue => queue.Literal()).Prepend(name).Prepend("services"))});");
                    code.Line($"services.AddScoped<{database.FullName}.Reads>();");
                    foreach (var aggregate in Sorted(aggregates, aggregate => aggregate.Type.FullName))
                    {
                        Store(code, aggregate, database.FullName);
                    }
                }

                foreach (var service in Sorted(services, service => service.Type))
                {
                    code.Line($"services.Add{service.Lifetime}<{service.Type}>();");
                    foreach (var contract in service.Interfaces)
                    {
                        code.Line($"services.Add{service.Lifetime}<{contract}>(static provider => provider.GetRequiredService<{service.Type}>());");
                    }
                }

                var ordered = Sorted(handlers, handler => handler.Type.FullName).ToList();
                foreach (var policy in module.Policies.Concat(ordered.Where(handler => handler.Feature is not null)
                    .SelectMany(handler => (handler.Feature!.Group?.Policies ?? []).Concat(handler.Feature.Policies))).Select(policy => policy.Type).Distinct())
                {
                    code.Line($"services.TryAddScoped<{policy}>();");
                }

                foreach (var handler in ordered)
                {
                    Handler(code, handler, module.Name, context.Database);
                }

                foreach (var workflow in Sorted(aggregates, aggregate => aggregate.Type.FullName).Where(aggregate => aggregate.IsWorkflow))
                {
                    Workflow(code, workflow, module.Name, context.Database);
                }

                if (context.Database is not null && handlers.Any(handler => handler.Feature?.Cached is not null))
                {
                    code.Line($"{Ef}.ModuleRegistration.AddCachedResponses(services);");
                }

                code.Line("OnConfigureServices(services);");
            }

            code.Line().Line("/// <summary>Implement to add registrations of your own.</summary>");
            code.Line("static partial void OnConfigureServices(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services);");

            if (context.HasAspNetCore)
            {
                code.Line().Line("/// <summary>Maps every feature that has a route. Called by the host.</summary>");
                using (code.Block("public static void MapEndpoints(global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints)"))
                {
                    foreach (var feature in Sorted(handlers, handler => handler.Type.FullName).Where(handler => handler.Feature?.Route is not null))
                    {
                        code.Line($"{feature.Type.FullName}.MapEndpoint(endpoints);");
                    }

                    code.Line("OnMapEndpoints(endpoints);");
                }

                code.Line().Line("/// <summary>Implement to map endpoints of your own.</summary>");
                code.Line("static partial void OnMapEndpoints(global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints);");
            }
        }

        return code.ToString();
    }

    public static string Host(HostModel host)
    {
        var code = new CodeWriter();
        code.Line("using Microsoft.Extensions.DependencyInjection.Extensions;").Line();
        code.Line("namespace Ryoiki;").Line();
        using (code.Block("internal static class RyoikiHostExtensions"))
        {
            code.Line("/// <summary>Adds every module this project references.</summary>");
            using (code.Block("public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddRyoiki(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, global::System.Action<global::Ryoiki.RyoikiBuilder> configure)"))
            {
                foreach (var contribution in host.Contributions.Where(contribution => contribution.ConfiguresServices))
                {
                    code.Line($"{contribution.Type}.ConfigureServices(services);");
                }

                if (host.HasAspNetCore)
                {
                    code.Line("global::Ryoiki.AspNetCore.FeatureEndpoints.AddServices(services);");
                }

                code.Line("configure(new global::Ryoiki.RyoikiBuilder(services));");
                code.Line("return services;");
            }

            if (host.HasAspNetCore)
            {
                code.Line().Line("/// <summary>Maps the endpoints of every module this project references.</summary>");
                using (code.Block("public static global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder MapRyoiki(this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints)"))
                {
                    foreach (var contribution in host.Contributions.Where(contribution => contribution.MapsEndpoints))
                    {
                        code.Line($"{contribution.Type}.MapEndpoints(endpoints);");
                    }

                    code.Line("return endpoints;");
                }
            }
        }

        return code.ToString();
    }

    private static void Store(CodeWriter code, AggregateModel aggregate, string database)
    {
        var mapper = PersistenceEmitter.MapperName(aggregate);
        var arguments = $"{database}, {aggregate.Type.FullName}, {aggregate.IdType}, {mapper.Replace("RowMapper", "Row")}, {mapper}";
        var contract = $"Store<{aggregate.Type.FullName}, {aggregate.IdType}>";
        if (!aggregate.IsWorkflow)
        {
            code.Line($"services.AddScoped<global::Ryoiki.IAggregate{contract}, {Ef}.AggregateStore<{arguments}>>();");
            return;
        }

        code.Line($"services.AddScoped<global::Ryoiki.IWorkflow{contract}, {Ef}.WorkflowStore<{arguments}>>();");
        code.Line($"services.AddScoped<global::Ryoiki.IAggregate{contract}>(static provider => provider.GetRequiredService<global::Ryoiki.IWorkflow{contract}>());");
    }

    private static void Handler(CodeWriter code, HandlerModel handler, string module, TypeDeclaration? database)
    {
        var type = handler.Type.FullName;
        switch (handler.Kind)
        {
            case HandlerKind.Feature:
                code.Line($"services.AddScoped<{type}.Handler>();");
                break;
            case HandlerKind.Event:
                Subscription(
                    code, handler.EveryHost, handler.EventName, handler.EventVersion, $"{module}.{handler.Type.LocalName}", $"{type}.Deliver", $"EventType = typeof({handler.Message})",
                    handler.EveryHost ? null : Inbox(database), OnError(handler.OnError), GaveUp());
                break;
            default:
                var job = handler.Job!;
                Job(code, module, job.Name, job.Cron, job.EveryTicks, $"{type}.Run", job.Queue, [.. Options(job, type, handler.Message), OnError(handler.OnError), GaveUp()]);
                break;
        }

        string? GaveUp() => handler.GaveUp is null ? null : $"GaveUp = {type}.OnGaveUp";
    }

    private static string?[] Options(JobModel job, string type, string? message) =>
    [
        message is null ? null : $"ArgsType = typeof({message})",
        job.TimeZone is null ? null : $"TimeZone = {job.TimeZone.Literal()}",
        job.Key is null ? null : $"Key = static args => global::Ryoiki.JobKey.Of((({message})args).{job.Key.Property})",
        job.Key?.IsUnique == true ? "Unique = true" : null,
        job.ExpiresAfterTicks == 0 ? null : $"ExpiresAfter = global::System.TimeSpan.FromTicks({job.ExpiresAfterTicks}L)",
        job.TimeoutTicks == 0 ? null : $"Timeout = global::System.TimeSpan.FromTicks({job.TimeoutTicks}L)",
        job.Batch == 0 ? null : $"Batch = new({job.Batch}, {type}.RunBatch)",
    ];

    private static void Workflow(CodeWriter code, AggregateModel workflow, string module, TypeDeclaration? database)
    {
        var runtime = $"{workflow.Type.FullName}.Runtime";
        foreach (var group in HandlerEmitter.EventGroups(workflow))
        {
            Subscription(
                code, false, group.Key.EventName, group.Key.EventVersion, $"{module}.{workflow.Type.LocalName}",
                $"{runtime}.{HandlerEmitter.EventMethod(workflow, group.Key.Event)}", $"EventType = typeof({group.Key.Event})", Inbox(database), OnError(workflow.OnError));
        }

        foreach (var handler in workflow.Handlers.Where(handler => handler.IsTimeout))
        {
            Job(code, module, PersistenceEmitter.TimeoutJob(workflow, handler), null, 0, $"{runtime}.{HandlerEmitter.TimeoutMethod(handler)}", null, "ArgsType = typeof(global::Ryoiki.TimeoutArgs)", OnError(workflow.OnError));
        }
    }

    private static string? Inbox(TypeDeclaration? database) => database is null ? null : $"Inbox = new {Ef}.ModuleInbox<{database.FullName}>()";

    private static string? OnError(EquatableArray<FailureRuleModel> rules) => rules.Count == 0 ? null : $"OnError = [{string.Join(", ", rules.Select(rule =>
        $"new(global::Ryoiki.Reaction.{rule.Reaction}{(rule.Exception is null ? $", Code: {rule.Code.Literal()}" : $", Exception: typeof({rule.Exception})")}{(rule.PauseTicks > 0 ? $", Pause: global::System.TimeSpan.FromTicks({rule.PauseTicks}L)" : "")})"))}]";

    /// <summary>An object initializer with whatever there is to set.</summary>
    private static string With(params string?[] values) => values.Where(value => value is not null).ToList() is { Count: > 0 } set ? $" {{ {string.Join(", ", set)} }}" : "";

    private static void Subscription(CodeWriter code, bool everyHost, string @event, int version, string handler, string method, params string?[] values) => code.Line(
        $"services.AddSingleton(new global::Ryoiki.{(everyHost ? "HostSubscription(new global::Ryoiki." : "")}EventSubscription({@event.Literal()}, {version}, {handler.Literal()}, static (provider, envelope, cancellationToken) => {method}(provider, envelope, {handler.Literal()}, cancellationToken)){With(values)}{(everyHost ? ")" : "")});");

    private static void Job(CodeWriter code, string module, string name, string? cron, long every, string method, string? queue, params string?[] values) => code.Line(
        $"services.AddSingleton(new global::Ryoiki.JobDefinition({module.Literal()}, {name.Literal()}, {cron.Literal()}, {(every > 0 ? $"global::System.TimeSpan.FromTicks({every}L)" : "null")}, {method}{(queue is null ? "" : $", {queue.Literal()}")}){With(values)});");

    private static IEnumerable<T> Sorted<T>(ImmutableArray<T> items, Func<T, string> key) => items.OrderBy(key, StringComparer.Ordinal);
}
