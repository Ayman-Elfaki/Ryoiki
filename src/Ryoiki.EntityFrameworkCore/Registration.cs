using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Ryoiki.EntityFrameworkCore;

internal sealed record DatabaseConfiguration(Action<IServiceProvider, DbContextOptionsBuilder, string> Configure);

public static class RyoikiBuilderExtensions
{
    /// <summary>Chooses the database for every module. The callback also receives the module's schema.</summary>
    public static RyoikiBuilder UseDatabase(this RyoikiBuilder builder, Action<DbContextOptionsBuilder, string> configure)
    {
        builder.Services.AddSingleton(new DatabaseConfiguration((_, options, schema) => configure(options, schema)));
        return builder;
    }

    /// <inheritdoc cref="UseDatabase(RyoikiBuilder, Action{DbContextOptionsBuilder, string})"/>
    public static RyoikiBuilder UseDatabase(
        this RyoikiBuilder builder, Action<IServiceProvider, DbContextOptionsBuilder, string> configure)
    {
        builder.Services.AddSingleton(new DatabaseConfiguration(configure));
        return builder;
    }

    /// <summary>Tunes the outbox and job workers.</summary>
    public static RyoikiBuilder ConfigureWorkers(this RyoikiBuilder builder, Action<WorkerOptions> configure)
    {
        var options = new WorkerOptions();
        configure(options);
        options.Validate();
        builder.Services.Replace(ServiceDescriptor.Singleton(options));
        return builder;
    }

    /// <summary>Tunes the cache for features with a <see cref="CachedAttribute"/>.</summary>
    public static RyoikiBuilder ConfigureCache(this RyoikiBuilder builder, Action<CacheOptions> configure)
    {
        var options = new CacheOptions();
        configure(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxBytes);
        builder.Services.Replace(ServiceDescriptor.Singleton(options));
        return builder;
    }
}

/// <summary>Called by generated modules.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ModuleRegistration
{
    /// <param name="queues">The queues that jobs of the module name.</param>
    public static void AddModuleDatabase<TDb>(this IServiceCollection services, string module, params string[] queues)
        where TDb : ModuleDbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new WorkerOptions());
        services.TryAddSingleton(provider => new HostFailureRules(provider.GetRequiredService<WorkerOptions>().Rules));
        services.TryAddSingleton<IEventTransport, InProcessTransport>();
        services.AddDbContext<TDb>((provider, options) =>
        {
            (provider.GetService<DatabaseConfiguration>() ?? throw new InvalidOperationException(
                "No database is configured. Call UseDatabase(...) inside AddRyoiki(...)."))
                .Configure(provider, options, module);
            options.AddInterceptors(ValueTranslation.Instance);
        });

        services.AddKeyedScoped<IUnitOfWork>(module, (provider, _) => provider.GetRequiredService<TDb>());
        services.AddKeyedScoped<IJobScheduler, JobScheduler<TDb>>(module);

        services.AddKeyedSingleton<IOperations>(module, (provider, _) => new Operations<TDb>(
            module,
            [
                provider.GetRequiredService<OutboxDispatcher<TDb>>(),
                provider.GetRequiredService<JobRunner<TDb>>(),
                .. queues.Select(queue => provider.GetRequiredKeyedService<JobRunner<TDb>>(queue)),
            ],
            ActivatorUtilities.CreateInstance<DeadEvents<TDb>>(provider, module),
            ActivatorUtilities.CreateInstance<DeadJobs<TDb>>(provider, module),
            ActivatorUtilities.CreateInstance<Schedules<TDb>>(provider, module)));
        services.AddSingleton(provider => provider.GetRequiredKeyedService<IOperations>(module));

        AddPump<TDb, OutboxDispatcher<TDb>>(services);
        AddPump<TDb, JobRunner<TDb>>(services);
        services.AddSingleton<HostListener<TDb>>();
        services.AddSingleton<IHostListener>(provider => provider.GetRequiredService<HostListener<TDb>>());
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<HostListener<TDb>>());
        foreach (var queue in queues)
        {
            services.AddKeyedSingleton(queue, (provider, _) => ActivatorUtilities.CreateInstance<JobRunner<TDb>>(provider, queue));
            services.AddSingleton<IModulePump>(provider => provider.GetRequiredKeyedService<JobRunner<TDb>>(queue));
            services.AddSingleton<IHostedService>(provider => new QueueWorker<TDb>(
                provider.GetRequiredKeyedService<JobRunner<TDb>>(queue), provider.GetRequiredService<WorkerOptions>()));
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TimeZones>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, QueueNames>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, QueueGauges>());
    }

    /// <summary>For a module with cached responses. All modules share the memory for them.</summary>
    public static void AddCachedResponses(this IServiceCollection services)
    {
        if (services.Any(service => service.ServiceType == typeof(CachedResponses)))
        {
            return;
        }

        services.TryAddSingleton(new CacheOptions());
        services.AddSingleton<CachedResponses>();
        services.AddSingleton(new HostSubscription(new EventSubscription(
            CachedResponses.Changed, 1, nameof(CachedResponses), static (provider, envelope, _) => CachedResponses.Hear(provider, envelope))));
    }

    private static void AddPump<TDb, TPump>(IServiceCollection services)
        where TDb : ModuleDbContext
        where TPump : class, IModulePump
    {
        services.AddSingleton<TPump>();
        services.AddSingleton<IModulePump>(provider => provider.GetRequiredService<TPump>());
        services.AddHostedService<PumpWorker<TDb, TPump>>();
    }
}
