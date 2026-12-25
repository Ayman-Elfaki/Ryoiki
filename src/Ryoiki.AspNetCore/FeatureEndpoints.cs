using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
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
    /// <summary>What the body is, for a verb that has one.</summary>
    public BodyKind Body { get; init; }

    /// <summary>Sends the items of the response one by one.</summary>
    public ResponseStream<TResponse>? Stream { get; init; }

    /// <summary>The part of the response that says whether it is still the same.</summary>
    public Func<TResponse, object?>? ETag { get; init; }

    /// <summary>The parameter of the message that <c>If-Match</c> fills.</summary>
    public string? IfMatch { get; init; }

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

    /// <param name="declarations">The module, the group if there is one, and the feature. Attributes on them, and on <c>Handle</c>, that are not Ryoiki's own are meant for ASP.NET Core.</param>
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
        var body = verb is "POST" or "PUT" or "PATCH" or "QUERY" ? options?.Body ?? BodyKind.Json : BodyKind.None;
        object[] attributes = [.. declarations.SelectMany(Attributes).Select(Complete)];
        var caching = attributes.OfType<ResponseCacheAttribute>().LastOrDefault() is { } attribute
            ? new ResponseCaching(attribute, endpoints.ServiceProvider, $"{module}.{feature}")
            : null;
        var endpoint = endpoints.MapMethods(route, [verb], async http =>
        {
            if (!await JsonBody.IsAccepted(http))
            {
                http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }

            var reader = await RequestReader.Create(http, body);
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
                    : await options!.Once!(http.RequestServices, message, new(key, await reader.Fingerprint()), http.RequestAborted);
                if (options?.Stream is { } stream && result.TryGetValue(out TResponse? items))
                {
                    await stream.Write(http, items, caching);
                }
                else
                {
                    await Write(http, result, caching, options?.ETag, route);
                }
            }
        });

        endpoint.WithName($"{module}.{feature}").WithTags(module);
        if (isPublic)
        {
            // Says so to ASP.NET Core as well. Otherwise a host that asks everyone to sign in would also ask here.
            endpoint.AllowAnonymous();
        }

        FeatureDescriptions.Describe(endpoint, body, verb, options, attributes);

        // The last one of a kind counts, so an attribute replaces what is said above, and that of a feature the one of its module.
        endpoint.WithMetadata(typeof(TResponse) == typeof(FileAnswer) ? [.. attributes.Except(FeatureDescriptions.FileTypes(attributes))] : attributes);
    }

    /// <summary>The framework cannot describe a <c>[Consumes]</c> without a type. Any will do, because its schema is replaced by that of the message.</summary>
    private static object Complete(object attribute) => attribute is IAcceptsMetadata { RequestType: null } accepts
        ? new AcceptsMetadata([.. accepts.ContentTypes], typeof(string), accepts.IsOptional)
        : attribute;

    /// <summary>Some attributes of ASP.NET Core only go on methods.</summary>
    private static IEnumerable<object> Attributes(Type declaration)
    {
        const BindingFlags own = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        IEnumerable<MemberInfo> members = [declaration, .. declaration.GetMember("Handle", MemberTypes.Method, own)];
        return members.SelectMany(member => member.GetCustomAttributes(inherit: false))
            .Where(attribute => attribute.GetType().Assembly != typeof(FeatureAttribute).Assembly);
    }

    internal static Task Write<TResponse>(
        HttpContext http, Result<TResponse> result, ResponseCaching? caching = null, Func<TResponse, object?>? etag = null, string route = "") where TResponse : notnull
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
            if (response is FileAnswer file)
            {
                return Send(http, file);
            }

            var answer = response as IAnswer;
            http.Response.StatusCode = answer?.Status ?? StatusCodes.Status200OK;
            if (answer?.Location is { } location)
            {
                http.Response.Headers.Location = Locations.Complete(http, route, location);
            }

            if (etag?.Invoke(response) is { } version && EntityTags.Write(http, version))
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return Task.CompletedTask;
            }

            return answer is null ? http.Response.WriteAsJsonAsync(response, http.RequestAborted)
                : answer.Body is { } body ? http.Response.WriteAsJsonAsync(body, typeof(TResponse).GetGenericArguments()[0], http.RequestAborted)
                : Task.CompletedTask;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    /// <summary>ASP.NET Core knows about ranges, and when a client has the file already.</summary>
    private static Task Send(HttpContext http, FileAnswer file)
    {
        var tag = file.ETag is { } version ? EntityTags.Of(version) : null;
        if (file.Stream is not { } stream)
        {
            return Results.Bytes(file.Bytes, file.ContentType, file.Name, enableRangeProcessing: true, file.LastModified, tag).ExecuteAsync(http);
        }

        // Also if it is not sent after all.
        http.Response.RegisterForDisposeAsync(stream);
        return Results.Stream(stream, file.ContentType, file.Name, file.LastModified, tag, enableRangeProcessing: stream.CanSeek).ExecuteAsync(http);
    }
}
