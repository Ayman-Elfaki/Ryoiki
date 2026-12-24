using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shop.Web;

/// <summary>What the shop says when it refuses: RFC 9457 plus the <c>code</c> of Ryoiki and the trace the host adds.</summary>
public sealed record Problem(string? Title, string? Code, string? TraceId, IReadOnlyDictionary<string, string[]>? Errors)
{
    public string Text => Errors is { Count: > 0 }
        ? string.Join(' ', Errors.Select(error => $"{error.Key}: {string.Join(' ', error.Value)}"))
        : Title ?? "The shop refused without saying why.";
}

public sealed record Reply(int Status, string Body)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public bool Ok => Status is >= 200 and < 300;

    public Problem? Problem => Ok ? null : Body.StartsWith('{') ? Read<Problem>() : new Problem(Body, null, null, null);

    public T Read<T>() => JsonSerializer.Deserialize<T>(Body, Json) ?? throw new JsonException($"The shop sent no {typeof(T).Name}.");
}

/// <summary>
/// Calls the shop for the current user. It adds the headers itself, because the handlers of an
/// <see cref="IHttpClientFactory"/> live in a scope of their own and would not see this tab's <see cref="Session"/>.
/// </summary>
public sealed class ShopClient(IHttpClientFactory clients, Session session, ILogger<ShopClient> logger)
{
    public const string Name = "shop";

    public Uri Address => clients.CreateClient(Name).BaseAddress!;

    public Task<Reply> Get(string path, Persona? by = null) => Send(HttpMethod.Get, path, null, by);

    /// <param name="key">The same one when a request is sent again, so that the shop does not do it twice.</param>
    public Task<Reply> Post(string path, object? body = null, Persona? by = null, string? key = null) => Send(HttpMethod.Post, path, body, by, key);

    public Task<Reply> Put(string path, object body, Persona? by = null) => Send(HttpMethod.Put, path, body, by);

    public Task<Reply> Patch(string path, object body, Persona? by = null) => Send(HttpMethod.Patch, path, body, by);

    public Task<Reply> Delete(string path, Persona? by = null) => Send(HttpMethod.Delete, path, null, by);

    private async Task<Reply> Send(HttpMethod method, string path, object? body, Persona? by, string? key = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        var persona = by ?? session.Current;
        if (persona.Id is { } id)
        {
            request.Headers.Add("X-User", id.ToString());
            request.Headers.Add("X-Role", persona.Roles);
        }

        try
        {
            using var response = await clients.CreateClient(Name).SendAsync(request);
            return new Reply((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(exception, "{Method} {Path} got no answer.", method, path);
            return new Reply(503, "The shop does not answer.");
        }
    }
}
