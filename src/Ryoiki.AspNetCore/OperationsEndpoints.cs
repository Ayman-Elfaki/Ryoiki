using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.AspNetCore;

/// <summary>Endpoints for whoever keeps the application running.</summary>
public static class OperationsEndpoints
{
    /// <summary>How late work may be before it counts as overdue, as for the health check.</summary>
    private static readonly TimeSpan OverdueAfter = TimeSpan.FromMinutes(5);

    /// <summary>As strict as it can be, because a property that is ignored could mean that far more is deleted than was meant.</summary>
    private static readonly JsonSerializerOptions Strict = new(WireReaders.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// Shows the queues of all modules, lets events and jobs that were given up be seen, tried again, corrected and discarded, and lets
    /// recurring jobs be paused, resumed and run at once.
    /// The answers have the data of events and jobs in them, whatever that is, so <typeparamref name="TPolicy"/> has to be strict.
    /// </summary>
    /// <typeparam name="TPolicy">Who may use them. Everyone else gets a 403.</typeparam>
    /// <param name="prefix">Where they are, such as <c>/ops</c>.</param>
    /// <returns>All of them, for example to call <c>RequireAuthorization</c> as well.</returns>
    /// <remarks>
    /// <c>{module}/events/dead</c> and <c>{module}/jobs/dead</c> list dead work, <c>…/groups</c> counts it, <c>…/retry</c> and
    /// <c>…/discard</c> take a <see cref="DeadFilter"/>, and <c>…/{id}/retry</c> takes an optional <c>payload</c>. <c>queues</c>
    /// counts the work of every queue. <c>{module}/schedules</c> lists the recurring jobs, and <c>…/{job}/pause</c>, <c>…/resume</c> and
    /// <c>…/trigger</c> change them. They are not in the OpenAPI document.
    /// </remarks>
    public static RouteGroupBuilder MapRyoikiOperations<TPolicy>(this IEndpointRouteBuilder endpoints, string prefix)
        where TPolicy : class, IPolicy
    {
        var group = endpoints.MapGroup(prefix);
        Map("GET", "queues", Queues);
        foreach (var type in Enum.GetValues<WorkType>())
        {
            var dead = $"{{module}}/{(type == WorkType.Event ? "events" : "jobs")}/dead";
            MapDead("GET", dead, List);
            MapDead("GET", $"{dead}/groups", Groups);
            MapDead("POST", $"{dead}/retry", (http, work) => Change(http, work.Retry));
            MapDead("POST", $"{dead}/discard", (http, work) => Change(http, work.Discard));
            MapDead("POST", $"{dead}/{{id:guid}}/retry", RetryOne);

            void MapDead<T>(string verb, string route, Func<HttpContext, IDeadWork, Task<Result<T>>> run) where T : notnull => Map(verb, route, http =>
                http.RequestServices.GetServices<IDeadWork>().FirstOrDefault(work => work.Type == type && work.Module == (string?)http.GetRouteValue("module")) is { } found
                    ? run(http, found)
                    : Task.FromResult(new Result<T>(new Error.NotFound("module"))));
        }

        const string schedules = "{module}/schedules";
        MapSchedules("GET", schedules, async (http, all) => new Result<IReadOnlyList<Schedule>>(await all.List(http.RequestAborted)));
        MapSchedules("POST", $"{schedules}/{{job}}/pause", ChangeJob((all, job, token) => all.Pause(job, token)));
        MapSchedules("POST", $"{schedules}/{{job}}/resume", ChangeJob((all, job, token) => all.Resume(job, token)));
        MapSchedules("POST", $"{schedules}/{{job}}/trigger", ChangeJob((all, job, token) => all.Trigger(job, token)));
        return group;

        void MapSchedules<T>(string verb, string route, Func<HttpContext, ISchedules, Task<Result<T>>> run) where T : notnull => Map(verb, route, http =>
            http.RequestServices.GetServices<ISchedules>().FirstOrDefault(all => all.Module == (string?)http.GetRouteValue("module")) is { } found
                ? run(http, found)
                : Task.FromResult(new Result<T>(new Error.NotFound("module"))));

        static Func<HttpContext, ISchedules, Task<Result<Success>>> ChangeJob(Func<ISchedules, string, CancellationToken, Task<Result>> change) =>
            async (http, all) => (await change(all, (string)http.GetRouteValue("job")!, http.RequestAborted)).AsResult();

        // The policy is not a filter of the group, because it has to be asked however these are mapped.
        void Map<T>(string verb, string route, Func<HttpContext, Task<Result<T>>> run) where T : notnull => group.MapMethods(route, [verb], async http =>
        {
            http.Response.Headers.CacheControl = "no-store";
            await FeatureEndpoints.Write(http, await FeatureRuntime.Run<T>(async () => await Allows<TPolicy>(http) ? await run(http) : new Error.Forbidden()));
        });
    }

    private static ValueTask<bool> Allows<TPolicy>(HttpContext http) where TPolicy : class, IPolicy =>
        ActivatorUtilities.GetServiceOrCreateInstance<TPolicy>(http.RequestServices)
            .Allows(http.RequestServices.GetRequiredService<ICurrentUser>(), http.RequestAborted);

    private static async Task<Result<IReadOnlyList<QueueStatus>>> Queues(HttpContext http)
    {
        List<QueueStatus> all = [];
        foreach (var pump in http.RequestServices.GetServices<IModulePump>())
        {
            all.Add(await pump.GetStatus(OverdueAfter, http.RequestAborted));
        }

        return new Result<IReadOnlyList<QueueStatus>>(all);
    }

    private static async Task<Result<Page<DeadItem>>> List(HttpContext http, IDeadWork work)
    {
        var reader = await RequestReader.Create(http, hasBody: false);
        var filter = Filter(reader);
        var cursor = reader.Optional<Cursor>("cursor", WireReaders.Value<Cursor, string>);
        var size = reader.OptionalStruct<int>("size", WireReaders.Scalar);
        var withTotal = reader.OptionalStruct<bool>("withTotal", WireReaders.Scalar);
        return reader.IsValid
            ? await work.List(filter, cursor, size ?? 20, withTotal ?? false, http.RequestAborted)
            : new Error.Validation(reader.Violations);
    }

    private static async Task<Result<IReadOnlyList<DeadGroup>>> Groups(HttpContext http, IDeadWork work)
    {
        var reader = await RequestReader.Create(http, hasBody: false);
        var filter = Filter(reader);
        return reader.IsValid
            ? await work.Groups(filter, http.RequestAborted)
            : new Result<IReadOnlyList<DeadGroup>>(new Error.Validation(reader.Violations));
    }

    private static DeadFilter Filter(RequestReader reader) => new()
    {
        Name = reader.Optional<string>("name", WireReaders.Scalar),
        Kind = reader.Optional<string>("kind", WireReaders.Scalar),
        Since = reader.OptionalStruct<DateTimeOffset>("since", WireReaders.Scalar),
        Until = reader.OptionalStruct<DateTimeOffset>("until", WireReaders.Scalar),
        Ids = reader.Optional<IReadOnlyList<Guid>>("ids", WireReaders.List<Guid>(WireReaders.Scalar)),
    };

    private static async Task<Result<Changed>> Change(HttpContext http, Func<DeadFilter, CancellationToken, Task<Result<int>>> change) =>
        (await Read<DeadFilter>(http)).TryGetValue(out DeadFilter? filter, out var invalid)
            ? (await change(filter, http.RequestAborted)).Map(count => new Changed(count))
            : invalid;

    private static async Task<Result<Success>> RetryOne(HttpContext http, IDeadWork work)
    {
        var id = Guid.Parse((string)http.GetRouteValue("id")!);
        if (!await RequestReader.HasContent(http))
        {
            var retried = await work.Retry(new DeadFilter { Ids = [id] }, http.RequestAborted);
            return retried.Then<Success>(count => count == 1 ? default(Success) : new Error.NotFound($"dead {work.Type.ToString().ToLowerInvariant()}"));
        }

        return (await Read<Correction>(http)).TryGetValue(out Correction? correction, out var invalid)
            ? (await work.Retry(id, correction.Payload.GetRawText(), http.RequestAborted)).AsResult()
            : invalid;
    }

    /// <summary>Only JSON that says so. A browser does not send that to another site without asking it first.</summary>
    private static async Task<Result<T>> Read<T>(HttpContext http) where T : class
    {
        if (!http.Request.HasJsonContentType())
        {
            return new Error.Validation("$", "The body must be JSON, with the content type application/json.");
        }

        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.BodyReader, Strict, http.RequestAborted) is { } value
                ? value
                : new Error.Validation("$", "The body must be a JSON object.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidValueException)
        {
            return new Error.Validation((exception as JsonException)?.Path ?? "$", exception.Message);
        }
    }

    private static bool TryGetValue<T>(this Result<T> result, [NotNullWhen(true)] out T? value, [NotNullWhen(false)] out Error? error)
        where T : class
    {
        value = null;
        return !result.TryGetValue(out error) && result.TryGetValue(out value);
    }

    /// <param name="Count">How much dead work it was.</param>
    private sealed record Changed(int Count);

    private sealed record Correction(JsonElement Payload);
}
