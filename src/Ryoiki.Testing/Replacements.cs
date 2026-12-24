using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Testing;

/// <summary>
/// Puts something else in the place of a handler or a job, for example because the real one calls another system. Call these after
/// the modules are registered, as <c>ConfigureTestServices</c> does.
/// </summary>
public static class Replacements
{
    /// <summary>
    /// Replaces an event handler, or a workflow for all its events. The event counts as handled unless <paramref name="handle"/>
    /// throws. Then what <c>[OnError]</c> and <c>GaveUp</c> of the real one say applies. Like the real one it is not called again for
    /// an event that it is done with, for example because another handler failed.
    /// </summary>
    /// <param name="handler">The module and the name of the type, such as <c>billing.OnOrderPlaced</c>.</param>
    public static IServiceCollection ReplaceHandler(
        this IServiceCollection services, string handler, Func<EventEnvelope, CancellationToken, Task> handle)
    {
        // In place of the inbox, which belongs to the unit of work of the real handler.
        var handled = new ConcurrentDictionary<Guid, bool>();
        return services.Any(service => !service.IsKeyedService && service.ImplementationInstance is HostSubscription { Handler: var every } && every.Handler == handler)
            ? services.Replace<HostSubscription>("handler", handler, subscription => subscription.Handler.Handler, subscription => new(Replaced(subscription.Handler)))
            : services.Replace<EventSubscription>("handler", handler, subscription => subscription.Handler, Replaced);

        EventSubscription Replaced(EventSubscription subscription) => subscription with
        {
            Deliver = async (provider, envelope, cancellationToken) =>
            {
                if (subscription.Inbox is { } inbox && await inbox.Find(provider, envelope, handler, cancellationToken) is { } known)
                {
                    return known;
                }

                if (!handled.ContainsKey(envelope.Id))
                {
                    await handle(envelope, cancellationToken);
                    handled[envelope.Id] = true;
                }

                return new Delivery.Done();
            },
        };
    }

    /// <summary>
    /// Replaces a job, also one that runs in batches. It counts as done unless <paramref name="run"/> throws. Then what <c>[OnError]</c> and <c>GaveUp</c> of the real
    /// one say applies.
    /// </summary>
    /// <param name="job">The module and the name of the job, such as <c>orders.send-receipt</c>.</param>
    public static IServiceCollection ReplaceJob(this IServiceCollection services, string job, Func<CancellationToken, Task> run) =>
        services.ReplaceJob(job, (_, cancellationToken) => run(cancellationToken));

    /// <inheritdoc cref="ReplaceJob(IServiceCollection, string, Func{CancellationToken, Task})"/>
    public static IServiceCollection ReplaceJob<TArgs>(
        this IServiceCollection services, string job, Func<TArgs, CancellationToken, Task> run) =>
        services.ReplaceJob(job, (args, cancellationToken) => run(
            args is not null && JsonSerializer.Deserialize<TArgs>(args, StoredJson.Options) is { } value
                ? value
                : throw new JsonException($"The job {job} has no arguments."),
            cancellationToken));

    private static IServiceCollection ReplaceJob(this IServiceCollection services, string job, Func<string?, CancellationToken, Task> run) =>
        services.Replace<JobDefinition>("job", job, definition => $"{definition.Module}.{definition.Name}", definition => definition with
        {
            Run = async (_, args, cancellationToken) =>
            {
                await run(args, cancellationToken);
                return new Delivery.Done();
            },
            Batch = null,
        });

    /// <summary>A name that nobody has would leave the real one in place.</summary>
    private static IServiceCollection Replace<T>(
        this IServiceCollection services, string kind, string name, Func<T, string> nameOf, Func<T, T> replace) where T : class
    {
        var all = services.Select((descriptor, index) => (Index: index, Value: descriptor.IsKeyedService ? null : descriptor.ImplementationInstance as T))
            .Where(service => service.Value is not null).ToList();
        var found = all.Where(service => nameOf(service.Value!) == name).ToList();
        if (found is [])
        {
            throw new ArgumentException(
                $"There is no {kind} {name}. Known are: {string.Join(", ", all.Select(service => nameOf(service.Value!)).Distinct().Order(StringComparer.Ordinal))}.");
        }

        foreach (var (index, value) in found)
        {
            services[index] = ServiceDescriptor.Singleton(replace(value!));
        }

        return services;
    }
}
