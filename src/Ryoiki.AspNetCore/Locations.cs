using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ryoiki.AspNetCore;

/// <summary>Makes an address that a client can use out of one that a module knows.</summary>
internal static class Locations
{
    /// <summary>
    /// A module does not know where its host has put it, for example in a group for <c>/api</c>. So whatever the path of this request has in
    /// front of the feature's own route goes in front of the location as well.
    /// </summary>
    public static string Complete(HttpContext http, string route, string location)
    {
        if (!location.StartsWith('/') || location.StartsWith("//", StringComparison.Ordinal))
        {
            return Encode(location);
        }

        var added = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.PathSegments.Count - Segments(route).Length;
        var prefix = added > 0 ? "/" + string.Join('/', Segments(http.Request.Path.ToUriComponent()).Take(added.Value)) : "";
        return http.Request.PathBase.ToUriComponent() + prefix + Encode(location);
    }

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A header only holds ASCII. What has a meaning in a URL stays as it is, because only the feature knows whether it was meant.</summary>
    private static string Encode(string location) => location.All(IsPlain)
        ? location
        : string.Concat(location.EnumerateRunes().Select(rune => rune.IsAscii && IsPlain((char)rune.Value)
            ? rune.ToString()
            : string.Concat(Encoding.UTF8.GetBytes(rune.ToString()).Select(part => $"%{part:X2}"))));

    private static bool IsPlain(char character) => character is > ' ' and <= '~' and not '"' and not '<' and not '>';
}
