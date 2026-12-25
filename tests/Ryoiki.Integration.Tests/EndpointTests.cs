using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.AspNetCore;

namespace Ryoiki.Integration.Tests;

/// <summary>Attributes of ASP.NET Core on a feature or a module mean what they mean on any other endpoint.</summary>
public sealed class EndpointTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_feature_can_be_rate_limited()
    {
        await using var server = await DataTests.Server(
            configure: builder => builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("once", window =>
                (window.PermitLimit, window.Window) = (1, TimeSpan.FromHours(1)))),
            use: app => app.UseRouting().UseRateLimiter());
        var client = server.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/limited", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/limited", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/survey?numbers=2", Token)).StatusCode);
    }

    [Fact]
    public async Task A_feature_can_be_left_out_of_the_limit_for_all()
    {
        await using var server = await DataTests.Server(
            configure: builder => builder.Services.AddRateLimiter(options => options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetFixedWindowLimiter("all", _ => new() { PermitLimit = 1, Window = TimeSpan.FromHours(1) }))),
            use: app => app.UseRouting().UseRateLimiter());
        var client = server.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/cacheable", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/cacheable", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/unkept", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/unkept", Token)).StatusCode);
    }

    [Fact]
    public async Task The_server_can_keep_an_answer()
    {
        await using var server = await DataTests.Server(
            configure: builder => builder.Services.AddOutputCache(), use: app => app.UseRouting().UseOutputCache());
        var client = server.GetTestClient();
        Assert.Equal(await client.GetStringAsync("/kept", Token), await client.GetStringAsync("/kept", Token));
    }

    [Fact]
    public async Task Others_are_told_whether_they_may_keep_an_answer()
    {
        await using var server = await DataTests.Server();
        var client = server.GetTestClient();

        var kept = await client.GetAsync("/cacheable", Token);
        Assert.Equal("public, max-age=60", kept.Headers.CacheControl?.ToString());
        Assert.Equal(["Accept-Language"], kept.Headers.Vary);
        Assert.Equal("no-store, no-cache", (await client.GetAsync("/unkept", Token)).Headers.CacheControl?.ToString());

        // An error may be over a moment later.
        var failed = await client.GetAsync("/cacheable?fails=true", Token);
        Assert.Equal((HttpStatusCode.NotFound, null), (failed.StatusCode, failed.Headers.CacheControl));
    }

    [Theory]
    [InlineData("admin", HttpStatusCode.OK)]
    [InlineData("guest", HttpStatusCode.Forbidden)]
    public async Task What_asp_net_core_asks_comes_on_top_of_the_policy(string role, HttpStatusCode expected)
    {
        await using var server = await DataTests.Server(needsLogin: true, use: app => app.Use((http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, role), new Claim("office", "north"), new Claim("office", "south")], "test"));
            return next(http);
        }).UseRouting());

        var response = await server.GetTestClient().GetAsync("/roles", Token);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal("north south", await response.Content.ReadFromJsonAsync<string>(Token));
        }
    }

    [Fact]
    public async Task An_attribute_replaces_what_ryoiki_says()
    {
        await using var server = await DataTests.Server(openApi: true);
        var document = await server.GetTestClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        var operation = document.GetProperty("paths").GetProperty("/limited").GetProperty("get");
        Assert.Equal("Answers once.", operation.GetProperty("summary").GetString());
        Assert.Equal(["rare"], operation.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));
        Assert.Equal("boards.Limited", operation.GetProperty("operationId").GetString());
    }

    [Fact]
    public async Task An_attribute_of_the_module_is_on_every_endpoint_unless_the_feature_has_its_own()
    {
        await using var server = await DataTests.Server();
        var audiences = server.Services.GetRequiredService<EndpointDataSource>().Endpoints.ToDictionary(
            endpoint => endpoint.Metadata.GetMetadata<EndpointNameMetadata>()!.EndpointName,
            endpoint => endpoint.Metadata.GetMetadata<AudienceAttribute>()!.Name);
        Assert.Equal(("guests", "everyone"), (audiences["boards.Limited"], audiences["boards.Survey"]));
    }

    [Theory]
    [InlineData(null, 403, 403)]
    [InlineData("front", 201, 403)]
    [InlineData("back", 201, 200)]
    public async Task Every_endpoint_of_a_group_asks_its_policies(string? desk, int ring, int limits)
    {
        await using var server = await At(desk);
        using var client = server.GetTestClient();
        Assert.Equal(ring, (int)(await client.PostAsJsonAsync("/desk/bells", new { }, Token)).StatusCode);
        Assert.Equal(limits, (int)(await client.GetAsync("/desk/limited", Token)).StatusCode);
        Assert.Equal("\"nine to five\"", await client.GetStringAsync("/desk/hours", Token));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/hours", Token)).StatusCode);

        // Code that calls the feature is asked as well.
        await using var scope = server.Services.CreateAsyncScope();
        var called = await scope.ServiceProvider.GetRequiredService<RingBell.Handler>().Handle(new(null), Token);
        Assert.IsType<Error.Forbidden>(called.TryGetValue(out Error? error) ? error : null);
    }

    [Theory]
    [InlineData(null, "/desk/bells/1", "")]
    [InlineData(null, "/api/desk/bells/1", "/api")]
    [InlineData("https://example.com/hours", "https://example.com/hours", "/api")]
    public async Task A_location_is_in_the_same_group(string? where, string expected, string prefix)
    {
        await using var server = await At("front", prefix);
        var answer = await Answer.Of(await server.GetTestClient().PostAsJsonAsync($"{prefix}/desk/bells", new { where }, Token));
        Assert.Equal((201, expected), (answer.Status, answer["Location"]));
    }

    [Fact]
    public async Task An_attribute_of_a_group_is_between_those_of_the_module_and_the_feature()
    {
        await using var server = await DataTests.Server();
        var audiences = server.Services.GetRequiredService<EndpointDataSource>().Endpoints.ToDictionary(
            endpoint => endpoint.Metadata.GetMetadata<EndpointNameMetadata>()!.EndpointName,
            endpoint => endpoint.Metadata.GetMetadata<AudienceAttribute>()!.Name);
        Assert.Equal(("clerks", "managers", "everyone"), (audiences["boards.RingBell"], audiences["boards.DeskLimits"], audiences["boards.Survey"]));
    }

    [Fact]
    public async Task A_group_can_have_a_document_of_its_own()
    {
        await using var server = await DataTests.Server(openApi: true, configure: builder => builder.Services.AddOpenApi("desk", options => options.AddRyoiki()));
        var desk = await Paths("desk");
        Assert.Superset(new HashSet<string> { "/desk/bells", "/desk/hours", "/desk/limited", "/limited" }, desk);
        var rest = await Paths("v1");
        Assert.Contains("/limited", rest);
        Assert.DoesNotContain(rest, path => path.StartsWith("/desk", StringComparison.Ordinal));

        async Task<HashSet<string>> Paths(string name) =>
            [.. (await server.GetTestClient().GetFromJsonAsync<JsonElement>($"/openapi/{name}.json", Token)).GetProperty("paths").EnumerateObject().Select(path => path.Name)];
    }

    private static Task<WebApplication> At(string? desk, string prefix = "") => DataTests.Server(prefix: prefix, use: app =>
    {
        app.Use((http, next) =>
        {
            http.User = desk is null ? new() : new(new ClaimsIdentity([new Claim("desk", desk)], "test"));
            return next(http);
        });
        app.UseRouting();
    });
}
