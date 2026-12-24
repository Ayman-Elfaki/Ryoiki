using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Ryoiki.AspNetCore;

/// <summary>What <see cref="ResponseCacheAttribute"/> says. ASP.NET Core itself only reads it in controllers.</summary>
internal sealed class ResponseCaching
{
    private readonly string _cacheControl;
    private readonly bool _isNoCache;
    private readonly string? _vary;
    private readonly string[] _varyByQueryKeys;

    /// <exception cref="InvalidOperationException">It names a profile that does not exist, or does not say for how long.</exception>
    public ResponseCaching(ResponseCacheAttribute attribute, IServiceProvider services, string endpoint)
    {
        var profile = attribute.GetCacheProfile(services.GetRequiredService<IOptions<MvcOptions>>().Value);
        _isNoCache = profile.Location == ResponseCacheLocation.None;
        _vary = profile.VaryByHeader;
        _varyByQueryKeys = profile.VaryByQueryKeys ?? [];
        _cacheControl = (profile.NoStore, profile.Duration, profile.Location) switch
        {
            (true, _, ResponseCacheLocation.None) => "no-store,no-cache",
            (true, _, _) => "no-store",
            (_, null, _) => throw new InvalidOperationException($"[ResponseCache] of {endpoint} needs a Duration, unless NoStore is set."),
            (_, var seconds, ResponseCacheLocation.None) => $"no-cache,max-age={seconds}",
            (_, var seconds, ResponseCacheLocation.Client) => $"private,max-age={seconds}",
            (_, var seconds, _) => $"public,max-age={seconds}",
        };
    }

    public void Write(HttpContext http)
    {
        http.Response.Headers.CacheControl = _cacheControl;
        if (_isNoCache)
        {
            http.Response.Headers.Pragma = "no-cache";
        }

        if (!string.IsNullOrEmpty(_vary))
        {
            http.Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, _vary.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }

        if (_varyByQueryKeys is not [])
        {
            var feature = http.Features.Get<IResponseCachingFeature>()
                ?? throw new InvalidOperationException("VaryByQueryKeys needs app.UseResponseCaching().");
            feature.VaryByQueryKeys = _varyByQueryKeys;
        }
    }
}
