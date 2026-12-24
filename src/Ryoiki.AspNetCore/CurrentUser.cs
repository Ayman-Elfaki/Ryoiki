using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Ryoiki.AspNetCore;

/// <summary>The authenticated caller of the current request. Outside a request nobody is signed in.</summary>
public sealed class HttpUser(IHttpContextAccessor http) : ICurrentUser
{
    private ClaimsPrincipal? Principal => http.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public TId Id<TId>() where TId : struct, IId<TId> =>
        IsAuthenticated
        && Guid.TryParse(Principal!.FindFirstValue(ClaimTypes.NameIdentifier) ?? Principal!.FindFirstValue("sub"), out var id)
        && id != Guid.Empty
            ? TId.From(id)
            : throw new AccessDeniedException();

    public bool HasClaim(string type, string value) => IsAuthenticated && Principal!.HasClaim(type, value);

    public IReadOnlyList<string> Claims(string type) =>
        IsAuthenticated ? [.. Principal!.FindAll(type).Select(claim => claim.Value)] : [];
}
