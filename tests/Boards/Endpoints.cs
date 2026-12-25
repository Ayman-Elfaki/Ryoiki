using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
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

/// <summary>Everything here is for those who work at the desk, and has a document of its own.</summary>
[FeatureGroup("/desk"), Require<AtDesk>, EndpointGroupName("desk"), Audience("clerks")]
public static class Desk;

public sealed class AtDesk : IPolicy
{
    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(user.HasClaim("desk", "front") || user.HasClaim("desk", "back"));
}

public sealed class InTheBack : IPolicy
{
    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(user.HasClaim("desk", "back"));
}

/// <summary>The policy of the group is enough. The location is one in the same group.</summary>
[Feature(Verb.Post, "/bells", Group = typeof(Desk))]
public static partial class RingBell
{
    public sealed record Command(string? Where);

    static Created<string> Handle(Command command) => new(command.Where ?? "/bells/1", "ding");
}

/// <summary>The same route as in no group, and a policy on top of the one that the group has.</summary>
[Feature(Verb.Get, "/limited", Group = typeof(Desk)), Require<InTheBack>, Audience("managers")]
public static partial class DeskLimits
{
    static string Handle() => "none";
}

[Feature(Verb.Get, "/hours", Group = typeof(Desk)), Public]
public static partial class DeskHours
{
    static string Handle() => "nine to five";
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
