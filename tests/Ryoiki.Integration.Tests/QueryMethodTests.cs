using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>The HTTP method QUERY reads like GET and has a body like POST.</summary>
public sealed class QueryMethodTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_is_asked_for_is_in_the_body()
    {
        await using var app = await HttpBoards.Start(postgres);
        await Create(app, "one", "two", "three");

        var answer = await Find(app, new { titles = new { anyOf = new[] { "two", "one", "four" } } });
        Assert.Equal((200, """{"found":["one","two"],"version":"one.1-two.1"}"""), (answer.Status, answer.Body));
        Assert.Equal("""["one"]""", (await Find(app, new { titles = new { anyOf = new[] { "two", "one" } } }, "X-Limit", "1")).Json.GetProperty("found").ToString());
        Assert.Equal((200, "5"), await app.Send(HttpMethod.Query, "/lengths", new StringContent("a\"b c", Encoding.UTF8, "text/plain")) is var raw ? (raw.Status, raw.Body) : default);
    }

    [Fact]
    public async Task What_is_wrong_is_named_as_for_any_other_body()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.Equal((400, "Is required."), await Find(app, new { }) is var missing ? (missing.Status, missing.Problem("titles")) : default);
        Assert.Equal(400, (await Find(app, null)).Status);
        Assert.Equal(400, (await Find(app, "{")).Status);
        Assert.Equal(415, (await Find(app, new StringContent("{}", Encoding.UTF8, "text/plain"))).Status);
        Assert.Equal(404, (await app.Send(HttpMethod.Query, "/tickets/used/search", new { titles = new { anyOf = Array.Empty<string>() } })).Status);

        // Nobody can mistake it for something that writes, or that has everything in its address.
        Assert.Equal(405, (await app.Send(HttpMethod.Post, "/tickets/open/search", new { titles = new { anyOf = Array.Empty<string>() } })).Status);
        Assert.Equal(405, (await app.Send(HttpMethod.Get, "/tickets/open/search")).Status);
    }

    [Fact]
    public async Task What_the_caller_has_already_is_not_sent_again()
    {
        await using var app = await HttpBoards.Start(postgres);
        await Create(app, "one");
        var body = new { titles = new { anyOf = new[] { "one", "two" } } };
        var tag = (await Find(app, body))["ETag"]!;
        Assert.Equal((304, ""), await Find(app, body, "If-None-Match", tag) is var same ? (same.Status, same.Body) : default);

        await Create(app, "two");
        Assert.Equal((200, "\"one.1-two.1\""), await Find(app, body, "If-None-Match", tag) is var other ? (other.Status, other["ETag"]) : default);
    }

    [Fact]
    public async Task An_answer_is_never_kept_for_another_body()
    {
        await using var app = await HttpBoards.Start(
            postgres, services: services => services.AddOutputCache(), use: host => host.UseRouting().UseOutputCache());
        await Create(app, "one", "two");
        Assert.Equal("""["one"]""", (await Find(app, new { titles = new { anyOf = new[] { "one" } } })).Json.GetProperty("found").ToString());
        Assert.Equal("""["two"]""", (await Find(app, new { titles = new { anyOf = new[] { "two" } } })).Json.GetProperty("found").ToString());
    }

    [Fact]
    public async Task The_document_describes_the_body()
    {
        await using var server = await DataTests.Server(openApi: true);
        var document = await server.GetTestClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        var search = document.GetProperty("paths").GetProperty("/tickets/{state}/search").GetProperty("query");
        Assert.Equal(["If-None-Match", "X-Limit", "state"], search.GetProperty("parameters").EnumerateArray().Select(parameter => parameter.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(["200", "304", "400", "default"], search.GetProperty("responses").EnumerateObject().Select(response => response.Name).Order(StringComparer.Ordinal));
        var body = search.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal(["titles"], body.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Equal(["titles"], body.GetProperty("required").EnumerateArray().Select(name => name.GetString()));
    }

    private static async Task Create(HttpBoards app, params string[] titles)
    {
        foreach (var title in titles)
        {
            Assert.Equal(201, (await app.Send(HttpMethod.Post, "/tickets/orders", new { title }, headers: ["Idempotency-Key", title])).Status);
        }
    }

    private static Task<Answer> Find(HttpBoards app, object? body, params string[] headers) =>
        app.Send(HttpMethod.Query, "/tickets/open/search", body, headers: headers);
}
