using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ryoiki.AspNetCore;

/// <summary>Reads a message from a request; false when it recorded violations. Implemented by generated code.</summary>
public delegate bool ReadRequest<TMessage>(RequestReader reader, out TMessage message);

/// <summary>What an endpoint does besides running its feature. Set by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class EndpointOptions<TMessage, TResponse>
    where TMessage : notnull
    where TResponse : notnull
{
    /// <summary>The part of the response that says whether it is still the same.</summary>
    public Func<TResponse, object?>? ETag { get; init; }

    /// <summary>Runs the feature, or answers like the first time if the request is a repeated one.</summary>
    public Func<IServiceProvider, TMessage, IdempotencyKey, CancellationToken, Task<Result<TResponse>>>? Once { get; init; }

    /// <summary>Runs only what comes before <c>Handle</c>.</summary>
    public Func<IServiceProvider, TMessage, CancellationToken, Task<Result<Success>>>? Check { get; init; }
}

/// <summary>Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FeatureEndpoints
{
    public static void AddServices(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Scoped<ICurrentUser, HttpUser>());
        services.TryAddSingleton<IErrorMapper, ErrorMapper>();
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
    }

    /// <param name="declarations">The module and the feature. Attributes on them, and on <c>Handle</c>, that are not Ryoiki's own are meant for ASP.NET Core.</param>
    public static void Map<TMessage, TResponse>(
        IEndpointRouteBuilder endpoints,
        string verb,
        string route,
        string module,
        string feature,
        bool isPublic,
        Type[] declarations,
        ReadRequest<TMessage> read,
        Func<IServiceProvider, TMessage, CancellationToken, Task<Result<TResponse>>> handle,
        EndpointOptions<TMessage, TResponse>? options = null)
        where TMessage : notnull
        where TResponse : notnull
    {
        var hasBody = verb is "POST" or "PUT" or "PATCH";
        object[] attributes = [.. declarations.SelectMany(Attributes)];
        var caching = attributes.OfType<ResponseCacheAttribute>().LastOrDefault() is { } attribute
            ? new ResponseCaching(attribute, endpoints.ServiceProvider, $"{module}.{feature}")
            : null;
        var endpoint = endpoints.MapMethods(route, [verb], async http =>
        {
            var reader = await RequestReader.Create(http, hasBody);
            var isCheck = options?.Check is not null && reader.IsCheck();
            var key = options?.Once is not null && !isCheck ? reader.IdempotencyKey() : null;
            if (!read(reader, out var message))
            {
                await Write<TResponse>(http, new Error.Validation(reader.Violations));
            }
            else if (isCheck)
            {
                await Write(http, await options!.Check!(http.RequestServices, message, http.RequestAborted));
            }
            else
            {
                var result = key is null
                    ? await handle(http.RequestServices, message, http.RequestAborted)
                    : await options!.Once!(http.RequestServices, message, new(key, reader.Fingerprint()), http.RequestAborted);
                await Write(http, result, caching, options?.ETag);
            }
        });

        endpoint.WithName($"{module}.{feature}").WithTags(module);
        if (isPublic)
        {
            // Says so to ASP.NET Core as well. Otherwise a host that asks everyone to sign in would also ask here.
            endpoint.AllowAnonymous();
        }

        FeatureDescriptions.Describe(endpoint, hasBody, verb, options);

        // The last one of a kind counts, so an attribute replaces what is said above, and that of a feature the one of its module.
        endpoint.WithMetadata(attributes);
    }

    /// <summary>Some attributes of ASP.NET Core only go on methods.</summary>
    private static IEnumerable<object> Attributes(Type declaration)
    {
        const BindingFlags own = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        IEnumerable<MemberInfo> members = [declaration, .. declaration.GetMember("Handle", MemberTypes.Method, own)];
        return members.SelectMany(member => member.GetCustomAttributes(inherit: false))
            .Where(attribute => attribute.GetType().Assembly != typeof(FeatureAttribute).Assembly);
    }

    internal static Task Write<TResponse>(
        HttpContext http, Result<TResponse> result, ResponseCaching? caching = null, Func<TResponse, object?>? etag = null) where TResponse : notnull
    {
        if (result.TryGetValue(out Error? error))
        {
            if (error is Error.Unexpected unexpected)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(FeatureEndpoints))
                    .LogError("{Path} failed unexpectedly: {Detail}", http.Request.Path, unexpected.Detail);
            }

            var problem = http.RequestServices.GetRequiredService<IErrorMapper>().Map(error);
            http.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
            return http.Response.WriteAsJsonAsync(problem, problem.GetType(), options: null, "application/problem+json", http.RequestAborted);
        }

        // Not for errors, which may be over a moment later.
        caching?.Write(http);
        if (result.TryGetValue(out TResponse? response) && response is not Success)
        {
            if (etag?.Invoke(response) is { } version && EntityTags.Write(http, version))
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return Task.CompletedTask;
            }

            return http.Response.WriteAsJsonAsync(response, http.RequestAborted);
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }
}
