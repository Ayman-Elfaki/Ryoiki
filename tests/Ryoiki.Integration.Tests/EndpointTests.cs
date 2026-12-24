using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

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
}
