using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ryoiki.AspNetCore;

/// <summary>Reads a message from a request; false when it recorded violations. Implemented by generated code.</summary>
public delegate bool ReadRequest<TMessage>(RequestReader reader, out TMessage message);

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

    public static void Map<TMessage, TResponse>(
        IEndpointRouteBuilder endpoints,
        string verb,
        string route,
        string module,
        string feature,
        bool isPublic,
        ReadRequest<TMessage> read,
        Func<IServiceProvider, TMessage, CancellationToken, Task<Result<TResponse>>> handle)
        where TMessage : notnull
        where TResponse : notnull
    {
        var hasBody = verb is "POST" or "PUT" or "PATCH";
        var endpoint = endpoints.MapMethods(route, [verb], async http =>
        {
            var reader = await RequestReader.Create(http, hasBody);
            var result = read(reader, out var message)
                ? await handle(http.RequestServices, message, http.RequestAborted)
                : new Error.Validation(reader.Violations);
            await Write(http, result);
        });

        endpoint.WithName($"{module}.{feature}").WithTags(module);
        if (isPublic)
        {
            // Says so to ASP.NET Core as well. Otherwise a host that asks everyone to sign in would also ask here.
            endpoint.AllowAnonymous();
        }

        FeatureDescriptions.Describe<TMessage, TResponse>(endpoint, hasBody);
    }

    private static Task Write<TResponse>(HttpContext http, Result<TResponse> result) where TResponse : notnull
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

        if (result.TryGetValue(out TResponse? response) && response is not Success)
        {
            return http.Response.WriteAsJsonAsync(response, http.RequestAborted);
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }
}
