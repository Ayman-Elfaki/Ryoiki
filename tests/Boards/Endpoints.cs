using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.RateLimiting;
using Ryoiki;

namespace Boards;

/// <summary>Metadata of the application's own. The module has it as well.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AudienceAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

[Feature(Verb.Get, "/limited"), Public, EnableRateLimiting("once"), Tags("rare"), Audience("guests")]
public static partial class Limited
{
    [EndpointSummary("Answers once.")]
    static string Handle() => "limited";
}

/// <summary>What ASP.NET Core asks comes on top of the policy.</summary>
[Feature(Verb.Get, "/roles"), Require<SignedIn>, Authorize(Roles = "admin")]
public static partial class Roles
{
    static string Handle(ICurrentUser user) => string.Join(' ', user.Claims("office"));
}

/// <summary>Different every time, unless something keeps the answer.</summary>
[Feature(Verb.Get, "/kept"), Public, OutputCache(Duration = 60)]
public static partial class Kept
{
    static Guid Handle() => Guid.NewGuid();
}

[Feature(Verb.Get, "/cacheable"), Public, ResponseCache(Duration = 60, VaryByHeader = "Accept-Language")]
public static partial class Cacheable
{
    public sealed record Query(bool Fails = false);

    static Result<string> Handle(Query query) => query.Fails ? new Error.NotFound("Answer") : "cacheable";
}

[Feature(Verb.Get, "/unkept"), Public, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), DisableRateLimiting]
public static partial class Unkept
{
    static string Handle() => "unkept";
}
