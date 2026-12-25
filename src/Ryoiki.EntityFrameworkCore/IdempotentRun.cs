using System.ComponentModel;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>One run of a feature that answers a repeated request like the first one. Used by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class IdempotentRun<TResponse> where TResponse : notnull
{
    private readonly TimeSpan _keepFor;
    private readonly IdempotencyKey? _request;
    private readonly Proof _proof;

    private IdempotentRun(ModuleDbContext db, string feature, IdempotencyKey? request, string user, TimeProvider clock, TimeSpan keepFor) =>
        (_request, _keepFor, _proof) = (request, keepFor, new Proof(db, JobKey.Of($"request:{feature}:{user}"), JobKey.Of(request?.Key ?? ""), clock));

    /// <param name="request">Null if the feature is called from code, which knows whether it repeats itself.</param>
    /// <param name="keepFor">How long the response is known.</param>
    /// <param name="run">Calls <see cref="Keep"/> before it commits.</param>
    public static async Task<Result<TResponse>> Once(
        ModuleDbContext db, string feature, IdempotencyKey? request, ICurrentUser user, TimeProvider clock, TimeSpan keepFor,
        Func<IdempotentRun<TResponse>, Task<Result<TResponse>>> run, CancellationToken cancellationToken)
    {
        // Two callers that nobody can tell apart would get to see each other's responses.
        var caller = request is null ? "" : Caller(user) ?? throw new AccessDeniedException();
        var once = new IdempotentRun<TResponse>(db, feature, request, caller, clock, keepFor);
        if (request is null)
        {
            return await run(once);
        }

        if (await once.First(cancellationToken) is { } first)
        {
            return first;
        }

        await once._proof.RemoveExpired(cancellationToken);

        // Of two at the same time only one can add the key. The other one can also fail earlier, on what the first has changed.
        var result = await run(once);
        return result.Succeeded ? result : await once.First(cancellationToken) ?? result;
    }

    /// <summary>Has the next commit save the response.</summary>
    public void Keep(TResponse response)
    {
        if (_request is not null)
        {
            _proof.Add(_keepFor, _request.Fingerprint, JsonSerializer.Serialize(response, StoredJson.Options));
        }
    }

    /// <summary>Whether the same request has succeeded in the meantime, so that there is no reason to start over.</summary>
    public async Task<bool> IsRepeated(CancellationToken cancellationToken) => _request is not null && await First(cancellationToken) is not null;

    /// <summary>The response to the first request with the key, or null if there was none.</summary>
    private async Task<Result<TResponse>?> First(CancellationToken cancellationToken)
    {
        if (await _proof.Valid.Select(row => new { row.Fingerprint, row.Value }).FirstOrDefaultAsync(cancellationToken)
            is not { } known)
        {
            return null;
        }

        if (known.Fingerprint != _request!.Fingerprint)
        {
            return new DomainError("idempotency.key_reused", "This idempotency key was already used for another request.");
        }

        Activity.Current?.SetTag("ryoiki.repeated", true);
        try
        {
            return JsonSerializer.Deserialize<TResponse>(known.Value!, StoredJson.Options) is { } response ? response : Unreadable();
        }
        catch (JsonException)
        {
            return Unreadable();
        }

        // A release has changed the type since then.
        static Error Unreadable() => new Error.Conflict("This request has already succeeded, but its response is no longer available.", "idempotency.response_lost");
    }

    /// <summary>A machine often has an identity that is not an ID.</summary>
    private static string? Caller(ICurrentUser user) => !user.IsAuthenticated ? null
        : new[] { ClaimTypes.NameIdentifier, "sub", "client_id" }
            .Select(type => user.Claims(type).FirstOrDefault(value => value.Length > 0) is { } value ? $"{type}:{value}" : null)
            .FirstOrDefault(caller => caller is not null) ?? (WorkContext.IdOf(user) is { } id ? $"id:{id}" : null);
}
