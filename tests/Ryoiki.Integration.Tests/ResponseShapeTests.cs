using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>Responses that come bit by bit, or say more than their body.</summary>
public sealed class ResponseShapeTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_item_is_sent_as_soon_as_it_is_there()
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("one");
        using var response = await Open(server, "/ticks");
        Assert.Equal("application/jsonl", response.Content.Headers.ContentType?.ToString());

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        Assert.Equal("""{"text":"one","tone":"Loud"}""", await reader.ReadLineAsync(Token));
        wire.Items.Writer.TryWrite("two\nlines");
        Assert.Equal("""{"text":"two\nlines","tone":"Loud"}""", await reader.ReadLineAsync(Token));
        wire.Items.Writer.Complete();
        Assert.Null(await reader.ReadLineAsync(Token));
        Assert.True(wire.IsClosed);
    }

    [Fact]
    public async Task Many_items_at_once_and_none_at_all_are_fine()
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        for (var i = 0; i < 5000; i++)
        {
            wire.Items.Writer.TryWrite($"{i}");
        }

        wire.Items.Writer.Complete();
        Assert.Equal(5000, (await server.GetTestClient().GetStringAsync("/ticks", Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        using var none = await server.GetTestClient().GetAsync("/ticks", Token);
        Assert.Equal((200, "application/jsonl", ""), ((int)none.StatusCode, none.Content.Headers.ContentType?.ToString(), await none.Content.ReadAsStringAsync(Token)));
        Assert.Equal("[]", await server.GetTestClient().GetStringAsync("/ticks/all", Token));
    }

    [Theory]
    [InlineData("/ticks")]
    [InlineData("/news")]
    public async Task Until_the_first_item_a_stream_can_fail_like_anything_else(string path)
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        Assert.Equal(404, (int)(await server.GetTestClient().GetAsync("/ticks/none", Token)).StatusCode);

        wire.Items.Writer.TryWrite("denied");
        var denied = await Answer.Of(await server.GetTestClient().GetAsync(path, Token));
        Assert.Equal((403, "forbidden", "application/problem+json"), (denied.Status, denied.Code, denied["Content-Type"]));
        Assert.True(wire.IsClosed);

        wire.Items.Writer.TryWrite("broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.GetTestClient().GetAsync(path, Token));
    }

    /// <summary>A client must not take a part for the whole.</summary>
    [Fact]
    public async Task A_stream_that_fails_later_breaks_off()
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("one");
        using var response = await Open(server, "/ticks");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        Assert.NotNull(await reader.ReadLineAsync(Token));
        wire.Items.Writer.TryWrite("broken");
        await Assert.ThrowsAnyAsync<Exception>(async () => await reader.ReadLineAsync(Token));
    }

    [Fact]
    public async Task A_browser_gets_events()
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("one");
        using var response = await Open(server, "/ticks/sun");
        Assert.Equal("text/event-stream; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore);
        wire.Items.Writer.TryWrite("two");
        wire.Items.Writer.Complete();
        Assert.Equal("""
            data: {"text":"sun one","tone":"Loud"}

            data: {"text":"sun two","tone":"Loud"}


            """.ReplaceLineEndings("\n"), await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task An_event_can_have_a_type_and_an_id()
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("two\r\nlines");
        wire.Items.Writer.Complete();
        using var client = server.GetTestClient();
        client.DefaultRequestHeaders.Add("Last-Event-ID", "7");
        Assert.Equal("event: headline\nid: 7+1\nretry: 3000\ndata: two\ndata: lines\n\n", await client.GetStringAsync("/news", Token));
    }

    [Fact]
    public async Task An_idle_stream_says_that_it_is_alive()
    {
        var clock = new FakeTimeProvider();
        await using var server = await DataTests.Server(configure: builder => builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("one");
        using var response = await Open(server, "/news");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        while (await reader.ReadLineAsync(Token) != "")
        {
        }

        for (var i = 0; i < 3; i++)
        {
            var line = reader.ReadLineAsync(Token).AsTask();
            while (!line.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                await Task.WhenAny(line, Task.Delay(5, Token));
            }

            Assert.Equal((": keep-alive", ""), (await line, await reader.ReadLineAsync(Token)));
        }

        wire.Items.Writer.TryWrite("two");
        Assert.Equal("event: headline", await reader.ReadLineAsync(Token));
    }

    /// <summary>A browser would otherwise think that it is not connected, until a proxy gives up.</summary>
    [Fact]
    public async Task An_event_stream_starts_without_an_event()
    {
        var clock = new FakeTimeProvider();
        await using var server = await DataTests.Server(configure: builder => builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var opening = Open(server, "/news");
        while (!opening.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await Task.WhenAny(opening, Task.Delay(5, Token));
        }

        using var response = await opening;
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        Assert.Equal(": keep-alive", await reader.ReadLineAsync(Token));
        server.Services.GetRequiredService<Wire>().Items.Writer.TryWrite("one");
        string? line;
        while ((line = await reader.ReadLineAsync(Token)) is "" or ": keep-alive")
        {
        }

        Assert.Equal("event: headline", line);
    }

    [Theory]
    [InlineData("/ticks")]
    [InlineData("/news")]
    public async Task A_client_that_goes_away_ends_the_stream(string path)
    {
        await using var server = await DataTests.Server();
        var wire = server.Services.GetRequiredService<Wire>();
        wire.Items.Writer.TryWrite("one");
        var response = await Open(server, path);
        response.Dispose();
        for (var i = 0; !wire.IsClosed && i < 1000; i++)
        {
            await Task.Delay(10, Token);
        }

        Assert.True(wire.IsClosed);
    }

    [Fact]
    public async Task What_was_created_has_an_address()
    {
        await using var app = await HttpBoards.Start(postgres);
        var first = await Order();
        Assert.Equal((201, """{"title":"one","length":3}""", "\"3\""), (first.Status, first.Body, first["ETag"]));
        Assert.StartsWith("/tickets/0", first["Location"]);
        Assert.Equal(200, (await app.Send(HttpMethod.Get, first["Location"]!)).Status);

        // The address is a part of the answer.
        var again = await Order();
        Assert.Equal((first.Status, first.Body, first["Location"], first["ETag"]), (again.Status, again.Body, again["Location"], again["ETag"]));

        Task<Answer> Order() => app.Send(HttpMethod.Post, "/tickets/orders", new { Title = "one" }, headers: ["Idempotency-Key", "k"]);
    }

    /// <summary>A form looks different every time it is sent, although it is the same.</summary>
    [Fact]
    public async Task An_upload_can_be_repeated()
    {
        await using var app = await HttpBoards.Start(postgres);
        var first = await Scan([1, 2]);
        Assert.Equal((201, "\"a 2\""), (first.Status, first.Body));
        Assert.Equal(first["Location"], (await Scan([1, 2]))["Location"]);
        Assert.Equal("idempotency.key_reused", (await Scan([1, 3])).Code);
        Assert.Equal("idempotency.key_reused", (await Scan([1, 2], "b")).Code);

        Task<Answer> Scan(byte[] file, string title = "a") => app.Send(
            HttpMethod.Post, "/tickets/scans", new MultipartFormDataContent { { new StringContent(title), "title" }, { new ByteArrayContent(file), "scan", "scan.bin" } }, headers: ["Idempotency-Key", "k"]);
    }

    [Theory]
    [InlineData("/jobs/1?all=true", "/jobs/1?all=true")]
    [InlineData("/jobs/a b\u00fc", "/jobs/a%20b%C3%BC")]
    [InlineData("https://example.com/1", "https://example.com/1")]
    [InlineData("//example.com/1", "//example.com/1")]
    [InlineData("1", "1")]
    [InlineData("/a\r\nSet-Cookie: b", "/a%0D%0ASet-Cookie:%20b")]
    [InlineData(null, null)]
    public async Task What_has_begun_can_say_where_to_look(string? where, string? expected)
    {
        await using var server = await DataTests.Server();
        using var response = await server.GetTestClient().PostAsJsonAsync("/work", new { where }, Token);
        var answer = await Answer.Of(response);
        Assert.Equal((202, "", expected), (answer.Status, answer.Body, answer["Location"]));
    }

    [Fact]
    public async Task An_address_has_everything_that_the_host_puts_in_front_of_it()
    {
        await using var server = await DataTests.Server(use: app =>
        {
            app.UsePathBase("/shop");
            app.UseRouting();
        }, prefix: "/api/{tenant}");
        using var client = server.GetTestClient();
        var answer = await Answer.Of(await client.PostAsync("/shop/api/no%20rth/work/a/parts", null, Token));
        Assert.Equal((202, "\"begun\"", "/shop/api/no%20rth/work/a"), (answer.Status, answer.Body, answer["Location"]));
        Assert.Equal("/api/x/work/a", (await Answer.Of(await client.PostAsync("/api/x/work/a/parts/", null, Token)))["Location"]);
        var place = await Answer.Of(await client.PostAsync("/api/x/places", null, Token));
        Assert.Equal((201, "", "https://example.com/places/1"), (place.Status, place.Body, place["Location"]));
        Assert.Equal((404, "application/problem+json"), await Answer.Of(await client.PostAsJsonAsync("/api/x/work", new { where = "nowhere" }, Token)) is var none ? (none.Status, none["Content-Type"]) : default);
    }

    [Fact]
    public async Task A_file_is_sent_as_it_is()
    {
        await using var app = await HttpBoards.Start(postgres);
        var shown = await app.Send(HttpMethod.Get, "/files/digits");
        Assert.Equal((200, "0123456789", "text/plain", null, "bytes"), (shown.Status, shown.Body, shown["Content-Type"], shown["Content-Disposition"], shown["Accept-Ranges"]));

        var saved = await app.Send(HttpMethod.Get, "/files/report");
        Assert.Equal((200, "%PDF", "application/pdf"), (saved.Status, saved.Body, saved["Content-Type"]));
        Assert.StartsWith("attachment;", saved["Content-Disposition"]);
        Assert.Contains("filename*=UTF-8''Bericht%20M%C3%A4rz.pdf", saved["Content-Disposition"]);

        var packed = await app.Send(HttpMethod.Query, "/files", new { Names = new[] { "a", "b" } }, user: null);
        Assert.Equal((200, "a+b", "application/x-pack"), (packed.Status, packed.Body, packed["Content-Type"]));
    }

    [Theory]
    [InlineData("digits")]
    [InlineData("stream")]
    public async Task A_client_can_ask_for_a_part_of_a_file(string name)
    {
        await using var app = await HttpBoards.Start(postgres);
        var part = await app.Send(HttpMethod.Get, $"/files/{name}", headers: ["Range", "bytes=2-4"]);
        Assert.Equal((206, "234", "bytes 2-4/10"), (part.Status, part.Body, part["Content-Range"]));
        var beyond = await app.Send(HttpMethod.Get, $"/files/{name}", headers: ["Range", "bytes=20-"]);
        Assert.Equal((416, "", "bytes */10"), (beyond.Status, beyond.Body, beyond["Content-Range"]));
    }

    [Fact]
    public async Task A_file_that_cannot_seek_comes_as_a_whole()
    {
        await using var app = await HttpBoards.Start(postgres);
        var whole = await app.Send(HttpMethod.Get, "/files/live", headers: ["Range", "bytes=2-4"]);
        Assert.Equal((200, "0123456789", null), (whole.Status, whole.Body, whole["Content-Range"]));
        Assert.True(app.Services.GetRequiredService<Wire>().IsClosed);
    }

    [Fact]
    public async Task A_client_that_has_the_file_does_not_get_it_again()
    {
        await using var app = await HttpBoards.Start(postgres);
        var tag = (await app.Send(HttpMethod.Get, "/files/digits"))["ETag"]!;
        var same = await app.Send(HttpMethod.Get, "/files/digits", headers: ["If-None-Match", tag]);
        Assert.Equal((304, "", tag), (same.Status, same.Body, same["ETag"]));
        Assert.Equal(200, (await app.Send(HttpMethod.Get, "/files/digits", headers: ["If-None-Match", "\"other\""])).Status);

        Assert.Equal(304, (await app.Send(HttpMethod.Query, "/files", new { Names = new[] { "a" } }, headers: ["If-None-Match", "\"1\""])).Status);

        // Nobody reads the stream, but it still has to be closed.
        var unchanged = await app.Send(HttpMethod.Get, "/files/stream", headers: ["If-Modified-Since", $"{Download.Changed:R}"]);
        Assert.Equal((304, ""), (unchanged.Status, unchanged.Body));
        Assert.True(app.Services.GetRequiredService<Wire>().IsClosed);
    }

    [Fact]
    public async Task A_file_can_be_refused_like_anything_else()
    {
        await using var app = await HttpBoards.Start(postgres);
        var none = await app.Send(HttpMethod.Get, "/files/none");
        Assert.Equal((404, "application/problem+json"), (none.Status, none["Content-Type"]));
        var stranger = await app.Send(HttpMethod.Get, "/files/stream", user: null);
        Assert.Equal((403, "application/problem+json"), (stranger.Status, stranger["Content-Type"]));
        Assert.False(app.Services.GetRequiredService<Wire>().IsClosed);
    }

    [Fact]
    public async Task The_document_describes_them()
    {
        await using var server = await DataTests.Server(openApi: true);
        var document = await server.GetTestClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        var paths = document.GetProperty("paths");
        Assert.Equal("#/components/schemas/Tick", Schema("/ticks", "get", "200", "application/jsonl").GetProperty("$ref").GetString());
        Assert.Equal("#/components/schemas/Tick", Schema("/ticks/{name}", "get", "200", "text/event-stream").GetProperty("$ref").GetString());
        Assert.Equal("string", Schema("/news", "get", "200", "text/event-stream").GetProperty("type").GetString());
        Assert.Equal("array", Schema("/ticks/all", "get", "200", "application/json").GetProperty("type").GetString());

        foreach (var file in new[]
                 {
                     Schema("/files/{name}", "get", "200", "text/plain"), Schema("/files/{name}", "get", "200", "application/pdf"),
                     Schema("/files", "query", "200", "application/octet-stream"),
                 })
        {
            Assert.Equal("binary", (file.TryGetProperty("$ref", out var name)
                ? document.GetProperty("components").GetProperty("schemas").GetProperty(name.GetString()!.Split('/')[^1])
                : file).GetProperty("format").GetString());
        }

        Assert.Equal("#/components/schemas/OrderTicketResponse", Schema("/tickets/orders", "post", "201", "application/json").GetProperty("$ref").GetString());
        Assert.Equal(["Location", "ETag"], Response("/tickets/orders", "post", "201").GetProperty("headers").EnumerateObject().Select(header => header.Name));
        Assert.False(Response("/work", "post", "202").TryGetProperty("content", out _));
        Assert.True(Response("/places", "post", "201").GetProperty("headers").TryGetProperty("Location", out _));

        JsonElement Response(string path, string verb, string status) => paths.GetProperty(path).GetProperty(verb).GetProperty("responses").GetProperty(status);

        JsonElement Schema(string path, string verb, string status, string type) => Response(path, verb, status).GetProperty("content").GetProperty(type).GetProperty("schema");
    }

    private static async Task<HttpResponseMessage> Open(WebApplication server, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await server.GetTestClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
    }
}
