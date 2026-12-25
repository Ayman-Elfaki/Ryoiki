using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Ryoiki.AspNetCore;

/// <summary>
/// The types that the body of an endpoint may have, if there is one. Tells ASP.NET Core what the body is, but not its types, because routing
/// would refuse a request for the type of a body that it does not even have.
/// </summary>
internal sealed class JsonBody(Type message, IEnumerable<string> types) : IAcceptsMetadata
{
    private readonly MediaTypeHeaderValue[] _types = [.. types.Select(type => MediaTypeHeaderValue.Parse(type))];

    IReadOnlyList<string> IAcceptsMetadata.ContentTypes => [];

    Type IAcceptsMetadata.RequestType => message;

    bool IAcceptsMetadata.IsOptional => false;

    /// <summary>
    /// Some clients name a type without sending a body. That is fine, unless it comes from a page of another site, which can send an empty form
    /// with the cookies of whoever looks at it.
    /// </summary>
    public static async ValueTask<bool> IsAccepted(HttpContext http)
    {
        // An attribute such as [Consumes] replaces this one. Routing has already looked at its types.
        if (http.GetEndpoint()?.Metadata.GetMetadata<IAcceptsMetadata>() is not JsonBody body || body.Includes(http.Request.ContentType))
        {
            return true;
        }

        return !await RequestReader.HasContent(http)
            && http.RequestServices.GetService<ICsrfProtection>() is { } protection
            && (await protection.ValidateAsync(http)).IsAllowed;
    }

    private bool Includes(string? type) =>
        string.IsNullOrEmpty(type) || (MediaTypeHeaderValue.TryParse(type, out var sent) && _types.Any(sent.IsSubsetOf));
}
