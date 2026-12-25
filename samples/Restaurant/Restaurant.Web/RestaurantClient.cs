using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Restaurant.Web;

/// <summary>What the restaurant says when it refuses: RFC 9457 plus the <c>code</c> of Ryoiki and the trace the host adds.</summary>
public sealed record Problem(string? Title, string? Code, string? TraceId, IReadOnlyDictionary<string, string[]>? Errors)
{
    public string Text => Errors is { Count: > 0 }
        ? string.Join(' ', Errors.Select(error => $"{error.Key}: {string.Join(' ', error.Value)}"))
        : Title ?? "The restaurant refused without saying why.";
}

public sealed record Reply(int Status, string Body)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public bool Ok => Status is >= 200 and < 300;

    public Problem? Problem => Ok ? null : Body.StartsWith('{') ? Read<Problem>() : new Problem(Body, null, null, null);

    public T Read<T>() => JsonSerializer.Deserialize<T>(Body, Json) ?? throw new JsonException($"The restaurant sent no {typeof(T).Name}.");
}

/// <summary>
/// Calls the restaurant for the current user. It adds the headers itself, because the handlers of an
/// <see cref="IHttpClientFactory"/> live in a scope of their own and would not see this tab's <see cref="Session"/>.
/// </summary>
public sealed class RestaurantClient(IHttpClientFactory clients, Session session, ILogger<RestaurantClient> logger)
{
    public const string Name = "restaurant";

    public Task<Reply> Get(string path) => Send(HttpMethod.Get, path, null);

    public Task<Reply> Post(string path, object? body = null) => Send(HttpMethod.Post, path, body);

    /// <param name="seen">The version that the user is looking at. If there is a newer one, the answer is a 412.</param>
    public Task<Reply> Put(string path, object body, long seen) => Send(HttpMethod.Put, path, body, seen);

    public Task<Reply> Patch(string path, object body) => Send(HttpMethod.Patch, path, body);

    public Task<Reply> Delete(string path) => Send(HttpMethod.Delete, path, null);

    private async Task<Reply> Send(HttpMethod method, string path, object? body, long? seen = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (seen is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{seen}\""));
        }

        if (session.Current.Id is { } id)
        {
            request.Headers.Add("X-User", id.ToString());
            request.Headers.Add("X-Role", session.Current.Roles);
        }

        try
        {
            using var response = await clients.CreateClient(Name).SendAsync(request);
            return new Reply((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(exception, "{Method} {Path} got no answer.", method, path);
            return new Reply(503, "The restaurant does not answer.");
        }
    }
}
