using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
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
