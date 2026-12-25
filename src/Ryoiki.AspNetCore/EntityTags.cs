using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Ryoiki.AspNetCore;

/// <summary>Says in the headers of HTTP which version of something a response shows, or a request is about.</summary>
internal static class EntityTags
{
    /// <summary>No aggregate has this version.</summary>
    private const long NoVersion = -1;

    /// <summary>Whether the caller has it already, so that there is no need to send it again.</summary>
    public static bool Write(HttpContext http, object version)
    {
        var tag = Of(JobKey.Of(version));
        http.Response.Headers.ETag = tag.ToString();

        // For a read it does not matter that a proxy has marked the tag as weak, for example because it compresses.
        return (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsQuery(http.Request.Method))
            && EntityTagHeaderValue.TryParseList(http.Request.Headers.IfNoneMatch, out var known)
            && known.Any(other => other.Equals(EntityTagHeaderValue.Any) || other.Compare(tag, useStrongComparison: false));
    }

    public static EntityTagHeaderValue Of(string version) => new($"\"{Text(version)}\"");

    /// <summary>
    /// The version in <c>If-Match</c>, or null if it does not name one. A tag that cannot be ours is no mistake in the request: it belongs
    /// to something else than what is there now.
    /// </summary>
    /// <param name="allowsAny">Whether <c>*</c> can be said, which asks for any version of something that exists.</param>
    public static long? Read(HttpRequest? request, bool allowsAny, Func<string, bool> fail)
    {
        if (request is null || request.Headers.IfMatch.Count == 0)
        {
            return null;
        }

        if (!EntityTagHeaderValue.TryParseList(request.Headers.IfMatch, out var tags) || tags is not [var tag] || (tag.Equals(EntityTagHeaderValue.Any) && !allowsAny))
        {
            fail("Must be one ETag in quotes, as it was sent with what you have seen.");
            return null;
        }

        return tag.Equals(EntityTagHeaderValue.Any) ? null
            : !tag.IsWeak && long.TryParse(tag.Tag.AsSpan().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version
            : NoVersion;
    }

    /// <summary>A tag cannot hold everything that a string can.</summary>
    private static string Text(string version) => version.All(character => character is > ' ' and <= '~' and not '"')
        ? version
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
}
