using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>Messages that come from more than the URL and JSON.</summary>
public sealed class RequestShapeTests
{
    private const string Board = "0199a000-0000-7000-8000-000000000001";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Headers_and_cookies_are_read_like_everything_else()
    {
        await using var server = await DataTests.Server();
        var answer = await Send(server, "/mirror/" + Board, Json(new { text = "hi", tenant = "from the body", mood = "Loud" }),
            "X-Tenant", "north", "Cookie", "theme=loud; other=1", "X-Tags", "1, 2", "X-Tags", "3", "X-Tone", "loud");
        Assert.Equal((200, """{"tenant":"north","theme":"Loud","text":"hi","tags":"1+2+3","tone":"Loud"}"""), (answer.Status, answer.Body));

        // Nothing but the header counts, and what is empty is not there.
        var bare = await Send(server, $"/mirror/{Board}?theme=loud&X-Tone=loud", Json(new { text = "hi", theme = "Loud" }), "X-Tenant", "north", "Cookie", "theme=", "X-Tags", "");
        Assert.Equal("""{"tenant":"north","theme":null,"text":"hi","tags":"","tone":"Calm"}""", bare.Body);
    }

    [Fact]
    public async Task All_that_is_wrong_is_named_as_it_was_sent()
    {
        await using var server = await DataTests.Server();
        var answer = await Send(server, "/mirror/x", Json(new { }), "X-Tenant", "no", "Cookie", "theme=5", "X-Tags", "1,x", "X-Tone", "calm", "X-Tone", "loud");
        Assert.Equal(400, answer.Status);
        Assert.Equal(
            ["X-Tags[1]", "X-Tenant", "X-Tone", "id", "text", "theme"],
            answer.Json.GetProperty("errors").EnumerateObject().Select(error => error.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Is given more than once.", answer.Problem("X-Tone"));
        Assert.Equal("Must be one of Calm, Loud.", answer.Problem("theme"));
        Assert.Equal("Is required.", (await Send(server, "/mirror/" + Board, Json(new { text = "hi" }))).Problem("X-Tenant"));
    }

    [Fact]
    public async Task A_read_can_use_headers_too()
    {
        await using var server = await DataTests.Server();
        using var client = server.GetTestClient();
        client.DefaultRequestHeaders.Add("Accept-Language", "de, en;q=0.5");
        Assert.Equal("\"nobody: de|en; q=0.5\"", await client.GetStringAsync("/peek", Token));
    }

    [Fact]
    public async Task A_form_of_a_browser_needs_its_token()
    {
        await using var server = await Protected();
        var (cookie, token) = await Tokens(server);
        var fields = new Dictionary<string, string> { ["name"] = "Ann", ["age"] = "", ["tones"] = "loud", ["born"] = "1990-02-03", ["greeting"] = "" };

        Assert.Equal((400, "The form comes from another site, or its antiforgery token is missing or invalid."), await Post() is var bare ? (bare.Status, bare.Problem("$")) : default);
        fields["__RequestVerificationToken"] = "guessed";
        Assert.Equal(400, (await Post()).Status);

        // An empty field is one that nobody has filled in.
        fields["__RequestVerificationToken"] = token;
        Assert.Equal((200, "\"Hello Ann ? Loud 1990\""), await Post() is var fine ? (fine.Status, fine.Body) : default);
        fields["name"] = "";
        fields["age"] = "1,5";
        Assert.Equal(("Is required.", "Must be a whole number."), await Post() is var wrong ? (wrong.Problem("name"), wrong.Problem("age")) : default);

        Task<Answer> Post() => Send(server, "/guestbook/" + Board, new FormUrlEncodedContent(fields), "Cookie", cookie);
    }

    [Fact]
    public async Task A_field_can_have_several_values()
    {
        await using var server = await Protected();
        var (cookie, token) = await Tokens(server);
        var answer = await Send(
            server, "/guestbook/" + Board,
            new FormUrlEncodedContent([new("name", "Ann"), new("tones", "loud"), new("tones", "calm"), new("AGE", "7"), new("greeting", "Hey"), new("__RequestVerificationToken", token)]),
            "Cookie", cookie);
        Assert.Equal("\"Hey Ann 7 Loud+Calm \"", answer.Body);
        Assert.Equal(415, (await Send(server, "/guestbook/" + Board, Json(new { name = "Ann" }), "Cookie", cookie)).Status);
    }

    /// <summary>A host that has no tokens is not open to every other site.</summary>
    [Theory]
    [InlineData("/guestbook/" + Board, "same-origin", null, 200)]
    [InlineData("/guestbook/" + Board, null, null, 200)]
    [InlineData("/guestbook/" + Board, "cross-site", null, 400)]
    [InlineData("/guestbook/" + Board, null, "https://evil.example", 400)]
    [InlineData("/pictures", "cross-site", "https://partner.example", 200)]
    public async Task A_form_of_another_site_is_refused(string path, string? site, string? origin, int expected)
    {
        await using var server = await DataTests.Server();
        using var form = new MultipartFormDataContent { { new StringContent("Ann"), "name" }, { new StringContent("Ann"), "title" }, { new ByteArrayContent([1]), "picture", "1.bin" } };
        string[] headers = [.. site is null ? [] : (string[])["Sec-Fetch-Site", site], .. origin is null ? [] : (string[])["Origin", origin]];
        var answer = await Send(server, path, form, headers);
        Assert.Equal(expected, answer.Status);
        Assert.Equal(expected == 400 ? "The form comes from another site, or its antiforgery token is missing or invalid." : null, answer.Json.ValueKind == JsonValueKind.Object ? answer.Problem("$") : null);
    }

    [Fact]
    public async Task Files_come_with_the_fields_of_their_form()
    {
        await using var server = await DataTests.Server();
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Holiday"), "title" },
            { new ByteArrayContent("sun"u8.ToArray()), "picture", "beach.txt" },
            { new ByteArrayContent([1]), "others", "1.bin" },
            { new ByteArrayContent([2]), "others", "2.bin" },
        };
        var answer = await Send(server, "/pictures", form);
        Assert.Equal((200, """{"title":"Holiday","picture":"beach.txt=sun","thumbnail":null,"others":2}"""), (answer.Status, answer.Body));
    }

    [Fact]
    public async Task What_is_wrong_with_a_form_is_the_mistake_of_its_sender()
    {
        await using var server = await DataTests.Server();
        using var twice = new MultipartFormDataContent
        {
            { new ByteArrayContent([1]), "picture", "1.bin" }, { new ByteArrayContent([2]), "picture", "2.bin" }, { new StringContent("not a file"), "thumbnail" },
        };
        var answer = await Send(server, "/pictures", twice);
        Assert.Equal((400, "Is given more than once.", "Is required.", null), (answer.Status, answer.Problem("picture"), answer.Problem("title"), answer.Problem("thumbnail")));

        Assert.Equal("The form is incomplete, invalid or too large.", (await Send(server, "/pictures", Raw("--x\r\nContent-Disposition: form-data; name=\"title\"\r\n\r\ncut", "multipart/form-data; boundary=x"))).Problem("$"));
        Assert.Equal(400, (await Send(server, "/pictures", Raw("", "multipart/form-data"))).Status);
        Assert.Equal(415, (await Send(server, "/pictures", new FormUrlEncodedContent([new("title", "a")]))).Status);
        Assert.Equal("Is required.", (await Send(server, "/pictures", null)).Problem("picture"));
    }

    [Fact]
    public async Task A_body_can_be_taken_as_it_is()
    {
        await using var server = await DataTests.Server();
        const string body = "{ \"any\" :1}";
        var signature = Convert.ToHexString(HMACSHA256.HashData("secret"u8, Encoding.UTF8.GetBytes(body)));
        Assert.Equal("\"shop 11 True\"", (await Send(server, "/hooks/shop?loud=true", Raw(body, "application/json"), "X-Signature", signature)).Body);
        Assert.Equal(403, (await Send(server, "/hooks/shop", Raw(body + " ", "application/json"), "X-Signature", signature)).Status);
        Assert.Equal(415, (await Send(server, "/hooks/shop", Raw(body, "text/plain"), "X-Signature", signature)).Status);

        var empty = await Send(server, "/hooks/shop", null);
        Assert.Equal((400, "The body is required.", "Is required."), (empty.Status, empty.Problem("$"), empty.Problem("X-Signature")));

        using var big = new ByteArrayContent(new byte[200_000]);
        Assert.Equal($"\"{Convert.ToHexString(SHA256.HashData(new byte[200_000]))}\"", (await Send(server, "/sums", big)).Body);
    }

    [Theory]
    [InlineData("text/plain", new byte[] { 0xc3, 0xbc }, "ü")]
    [InlineData("text/plain; charset=iso-8859-1", new byte[] { 0xfc }, "ü")]
    [InlineData("text/plain; charset=\"utf-16\"", new byte[] { 0xfc, 0 }, "ü")]
    [InlineData("text/plain", new byte[] { 0xef, 0xbb, 0xbf, 0x61 }, "a")]
    [InlineData("text/plain", new byte[0], "nothing")]
    [InlineData("text/plain", new byte[] { 0xfc }, null)]
    [InlineData("text/plain; charset=klingon", new byte[] { 0x61 }, null)]
    [InlineData("text/plain", new byte[] { 0x61, 0 }, null)]
    public async Task Text_is_read_in_the_encoding_that_the_request_names(string type, byte[] body, string? expected)
    {
        await using var server = await DataTests.Server();
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        using var response = await server.GetTestClient().PutAsync("/notes", content, Token);
        Assert.Equal(expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK, response.StatusCode);
        if (expected is not null)
        {
            Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(Token));
        }
    }

    [Theory]
    [InlineData("{}", "unchanged unchanged unchanged unchanged")]
    [InlineData("""{"name":"Ann","note":null,"age":null,"tone":"Loud","numbers":[1,2]}""", "Ann null null Loud 1+2")]
    [InlineData("""{"note":"x","age":3,"address":{"city":null}}""", "unchanged x 3 unchanged  True")]
    [InlineData("""{"address":{"street":"Main"}}""", "unchanged unchanged unchanged unchanged Main False")]
    [InlineData("""{"NAME":"Ann","Address":{"STREET":"Main"},"other":1,"OTHER":2}""", "Ann unchanged unchanged unchanged Main False")]
    public async Task A_patch_tells_what_was_left_out_from_what_is_null(string json, string expected)
    {
        await using var server = await DataTests.Server();
        foreach (var type in new[] { "application/json", "application/merge-patch+json" })
        {
            var answer = await Send(server, "/profiles/" + Board, Raw(json, type), HttpMethod.Patch);
            Assert.Equal((200, $"\"{expected}\""), (answer.Status, answer.Body));
        }
    }

    [Theory]
    [InlineData("""{"name":null}""", "name", "Is required.")]
    [InlineData("""{"tone":null}""", "tone", "Is required.")]
    [InlineData("""{"age":"x"}""", "age", "Must be a whole number.")]
    [InlineData("""{"note":"a","NOTE":"b"}""", "note", "Is given more than once.")]
    [InlineData("""{"address":{"street":"Main","\u0053treet":"Main"}}""", "address.street", "Is given more than once.")]
    [InlineData("""{"numbers":[1,null]}""", "numbers[1]", "Is required.")]
    [InlineData("""{"address":{"street":"x"}}""", "address.street", "Must be at least 3 characters.")]
    public async Task What_a_patch_changes_is_checked(string json, string path, string expected)
    {
        await using var server = await DataTests.Server();
        var answer = await Send(server, "/profiles/" + Board, Raw(json, "application/json"), HttpMethod.Patch);
        Assert.Equal((400, expected), (answer.Status, answer.Problem(path)));
    }

    [Fact]
    public async Task The_document_says_where_everything_goes()
    {
        await using var server = await DataTests.Server(openApi: true);
        var document = await server.GetTestClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        var paths = document.GetProperty("paths");

        var mirror = paths.GetProperty("/mirror/{id}").GetProperty("post");
        Assert.Equal(["path id True", "header X-Tenant True", "cookie theme False", "header X-Tags False", "header X-Tone False"], Parameters(mirror));
        Assert.Equal(["text"], Properties(Body(mirror, "application/json")));
        Assert.Equal(["header X-Tenant False", "header Accept-Language True"], Parameters(paths.GetProperty("/peek").GetProperty("get")));

        var form = paths.GetProperty("/guestbook/{id}").GetProperty("post");
        Assert.Equal(["name", "age", "tones", "born", "greeting"], Properties(Body(form, "multipart/form-data")));
        Assert.Equal(["name"], Body(form, "application/x-www-form-urlencoded").GetProperty("required").EnumerateArray().Select(name => name.GetString()));

        var files = Body(paths.GetProperty("/pictures").GetProperty("post"), "multipart/form-data");
        Assert.Equal(["title", "picture", "thumbnail", "others"], Properties(files));
        Assert.Equal("binary", Resolve(files.GetProperty("properties").GetProperty("picture")).GetProperty("format").GetString());
        Assert.Equal(["title", "picture"], files.GetProperty("required").EnumerateArray().Select(name => name.GetString()));

        var hook = paths.GetProperty("/hooks/{source}").GetProperty("post");
        Assert.Equal(["path source True", "header X-Signature True", "query loud False"], Parameters(hook));
        Assert.Equal("binary", Body(hook, "application/json").GetProperty("format").GetString());
        Assert.False(paths.GetProperty("/notes").GetProperty("put").GetProperty("requestBody").TryGetProperty("required", out var isRequired) && isRequired.GetBoolean());

        var patch = Body(paths.GetProperty("/profiles/{id}").GetProperty("patch"), "application/merge-patch+json");
        Assert.Equal(["name", "note", "age", "tone", "numbers", "address"], Properties(patch));
        Assert.False(patch.TryGetProperty("required", out var needed) && needed.GetArrayLength() > 0);
        Assert.Equal("\"string\"", patch.GetProperty("properties").GetProperty("name").GetProperty("type").GetRawText());
        Assert.Contains("null", patch.GetProperty("properties").GetProperty("note").GetProperty("type").GetRawText());
        Assert.Contains("null", patch.GetProperty("properties").GetProperty("age").GetProperty("type").GetRawText());
        var address = patch.GetProperty("properties").GetProperty("address").GetProperty("properties");
        Assert.Equal(3, Resolve(address.GetProperty("street")).GetProperty("minLength").GetInt32());
        Assert.Equal("null", address.GetProperty("city").GetProperty("oneOf")[0].GetProperty("type").GetString());
        Assert.Equal(3, Resolve(address.GetProperty("city").GetProperty("oneOf")[1]).GetProperty("minLength").GetInt32());
        Assert.DoesNotContain(document.GetProperty("components").GetProperty("schemas").EnumerateObject(), schema => schema.Name.Contains("Change", StringComparison.Ordinal));

        JsonElement Resolve(JsonElement schema) => schema.TryGetProperty("$ref", out var name)
            ? document.GetProperty("components").GetProperty("schemas").GetProperty(name.GetString()!.Split('/')[^1]) : schema;

        JsonElement Body(JsonElement operation, string type) => Resolve(operation.GetProperty("requestBody").GetProperty("content").GetProperty(type).GetProperty("schema"));

        static IEnumerable<string> Properties(JsonElement schema) => schema.GetProperty("properties").EnumerateObject().Select(property => property.Name);

        static IEnumerable<string> Parameters(JsonElement operation) => operation.GetProperty("parameters").EnumerateArray().Select(parameter =>
            $"{parameter.GetProperty("in").GetString()} {parameter.GetProperty("name").GetString()} {parameter.TryGetProperty("required", out var needed) && needed.GetBoolean()}");
    }

    private static Task<WebApplication> Protected() => DataTests.Server(
        configure: builder => builder.Services.AddAntiforgery(),
        use: app =>
        {
            app.UseRouting();
            app.UseAntiforgery();
            app.MapGet("/token", (IAntiforgery antiforgery, HttpContext http) => antiforgery.GetAndStoreTokens(http).RequestToken);
        });

    private static async Task<(string Cookie, string Token)> Tokens(WebApplication server)
    {
        using var response = await server.GetTestClient().GetAsync("/token", Token);
        return (response.Headers.GetValues("Set-Cookie").Single().Split(';')[0], await response.Content.ReadAsStringAsync(Token));
    }

    private static JsonContent Json(object body) => JsonContent.Create(body);

    private static ByteArrayContent Raw(string body, string type)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return content;
    }

    private static Task<Answer> Send(WebApplication server, string path, HttpContent? content, params string[] headers) =>
        Send(server, path, content, HttpMethod.Post, headers);

    private static async Task<Answer> Send(WebApplication server, string path, HttpContent? content, HttpMethod method, params string[] headers)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        for (var i = 0; i < headers.Length; i += 2)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(headers[i], headers[i + 1]));
        }

        using var response = await server.GetTestClient().SendAsync(request, Token);
        return await Answer.Of(response);
    }
}
