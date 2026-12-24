namespace Ryoiki.Integration.Tests;

/// <summary>What a request can say about what its caller has seen, and how it can ask without acting.</summary>
public sealed class PreconditionTests(Postgres postgres)
{
    private const string None = "0199a000-0000-7000-8000-0000000000ff";
    private const string Row = "SELECT title || ' ' || version FROM boards.tickets";

    [Theory]
    [InlineData(null, 200)]
    [InlineData("\"1\"", 304)]
    [InlineData("W/\"1\"", 304)]
    [InlineData("\"7\", \"1\"", 304)]
    [InlineData("*", 304)]
    [InlineData("\"2\"", 200)]
    [InlineData("1", 200)]
    public async Task What_the_caller_has_already_is_not_sent_again(string? known, int expected)
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = await Create(app);
        var answer = await app.Send(HttpMethod.Get, $"/tickets/{id}", headers: known is null ? [] : ["If-None-Match", known]);
        Assert.Equal((expected, "\"1\"", expected == 200), (answer.Status, answer["ETag"], answer.Body.Length > 0));
    }

    [Fact]
    public async Task What_is_not_there_has_no_version()
    {
        await using var app = await HttpBoards.Start(postgres);
        var answer = await app.Send(HttpMethod.Get, $"/tickets/{None}", headers: ["If-None-Match", "*"]);
        Assert.Equal((404, null), (answer.Status, answer["ETag"]));
    }

    [Fact]
    public async Task Any_text_can_be_a_tag()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.Equal((200, null), await Tag(null));
        Assert.Equal((200, "\"v1.2\""), await Tag("v1.2"));

        // Not everything can be in a header, but it still has to be the same every time.
        var (status, odd) = await Tag("a \"b\" \u00fc");
        Assert.Equal((200, 66), (status, odd!.Length));
        Assert.Equal((304, odd), await Tag("a \"b\" \u00fc", odd));
        Assert.Equal((200, false), await Tag("a \"b\" u", odd) is var (other, tag) ? (other, tag == odd) : default);

        async Task<(int, string?)> Tag(string? text, string? known = null)
        {
            var answer = await app.Send(HttpMethod.Get, text is null ? "/tags" : $"/tags?tag={Uri.EscapeDataString(text)}", headers: known is null ? [] : ["If-None-Match", known]);
            return (answer.Status, answer["ETag"]);
        }
    }

    [Theory]
    [InlineData(null, 204)]
    [InlineData("\"1\"", 204)]
    [InlineData("*", 204)]
    [InlineData("\"2\"", 412)]
    [InlineData("W/\"1\"", 412)]
    [InlineData("\"abc\"", 412)]
    [InlineData("\"-1\"", 412)]
    [InlineData("1", 400)]
    [InlineData("\"1\", \"2\"", 400)]
    public async Task Only_what_the_caller_has_seen_is_overwritten(string? seen, int expected)
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = await Create(app);

        // A version in the body does not count.
        var answer = await app.Send(HttpMethod.Put, $"/tickets/{id}/title?version=8", new { Title = "new", Version = 9 }, headers: seen is null ? [] : ["If-Match", seen]);
        Assert.Equal(expected, answer.Status);
        Assert.Equal(expected switch { 412 => "precondition_failed", 400 => "validation", _ => null }, answer.Body.Length == 0 ? null : answer.Code);
        Assert.Equal(expected == 204 ? "new 2" : "old 1", await app.Scalar<string>(Row));
    }

    [Fact]
    public async Task Whoever_has_seen_none_can_only_create_one()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.Equal(412, (await Save("first", "\"1\"")).Status);
        Assert.Equal(204, (await Save("first", null)).Status);
        Assert.Equal(412, (await Save("second", null)).Status);
        Assert.Equal("Must be one ETag in quotes, as it was sent with what you have seen.", (await Save("second", "*")).Problem("If-Match"));
        Assert.Equal(204, (await Save("second", "\"1\"")).Status);
        Assert.Equal("second 2", await app.Scalar<string>(Row));

        Task<Answer> Save(string title, string? seen) =>
            app.Send(HttpMethod.Put, $"/tickets/{None}", new { Title = title }, headers: seen is null ? [] : ["If-Match", seen]);
    }

    [Fact]
    public async Task A_version_that_everybody_has_to_know_is_required()
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = await Create(app);
        var missing = await Swap();
        Assert.Equal((400, "Is required. Send the ETag of what you have seen."), (missing.Status, missing.Problem("If-Match")));
        Assert.Equal(400, (await Swap("*")).Status);
        Assert.Equal(200, (await Swap("\"1\"")).Status);

        // A client that repeats its request still names the version from before it.
        Assert.Equal(200, (await Swap("\"1\"")).Status);
        Assert.Equal((422, "idempotency.key_reused"), await Swap("\"2\"") is var other ? (other.Status, other.Code) : default);
        Assert.Equal("new 2", await app.Scalar<string>(Row));

        Task<Answer> Swap(string? seen = null) => app.Send(
            HttpMethod.Post, $"/tickets/{id}/swap", new { Title = "new" }, headers: ["Idempotency-Key", "k", .. seen is null ? [] : (string[])["If-Match", seen]]);
    }

    [Fact]
    public async Task A_request_can_be_checked_without_being_carried_out()
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = await Create(app);
        Assert.Equal((204, ""), await Check() is var fine ? (fine.Status, fine.Body) : default);
        Assert.Equal("Must not be empty.", (await Check(title: "")).Problem("title"));
        Assert.Equal(412, (await Check(seen: "\"3\"")).Status);
        Assert.Equal(404, (await Check(of: None)).Status);
        Assert.Equal(403, (await Check(user: null)).Status);
        Assert.Equal((400, "Must be true or false."), await Check(ask: "yes") is var unclear ? (unclear.Status, unclear.Problem("validateOnly")) : default);
        Assert.Equal(400, (await Check(ask: "true&validateOnly=false")).Status);
        Assert.Equal("old 1", await app.Scalar<string>(Row));

        Assert.Equal(204, (await Check(ask: "false")).Status);
        Assert.Equal("new 2", await app.Scalar<string>(Row));

        Task<Answer> Check(string title = "new", string? seen = null, string? of = null, string? user = "0199a000-0000-7000-8000-00000000000a", string ask = "true") =>
            app.Send(HttpMethod.Put, $"/tickets/{of ?? id}/title?validateOnly={ask}", new { Title = title }, user, seen is null ? [] : ["If-Match", seen]);
    }

    [Fact]
    public async Task A_check_needs_no_key_and_uses_none_up()
    {
        await using var app = await HttpBoards.Start(postgres);
        var id = await Create(app);
        Assert.Equal((204, ""), await Send("?validateOnly=true") is var check ? (check.Status, check.Body) : default);
        Assert.Equal(204, (await Send("?validateOnly=true", "Idempotency-Key", "k")).Status);
        Assert.Equal((200, "{\"title\":\"new\"}"), await Send("", "Idempotency-Key", "k") is var real ? (real.Status, real.Body) : default);

        Task<Answer> Send(string query, params string[] headers) =>
            app.Send(HttpMethod.Post, $"/tickets/{id}/swap{query}", new { Title = "new" }, headers: ["If-Match", "\"1\"", .. headers]);
    }

    [Fact]
    public async Task An_endpoint_that_was_not_asked_to_allow_checks_ignores_them()
    {
        await using var app = await HttpBoards.Start(postgres);
        Assert.Equal(204, (await app.Send(HttpMethod.Put, $"/tickets/{None}?validateOnly=true", new { Title = "new" })).Status);
        Assert.Equal("new 1", await app.Scalar<string>(Row));
    }

    [Fact]
    public async Task The_document_describes_all_of_it()
    {
        await using var app = await HttpBoards.Start(postgres, openApi: true);
        var paths = (await app.Send(HttpMethod.Get, "/openapi/v1.json")).Json.GetProperty("paths");
        var read = paths.GetProperty("/tickets/{id}").GetProperty("get");
        Assert.Equal(["path id", "header If-None-Match"], Parameters(read));
        Assert.True(read.GetProperty("responses").GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
        Assert.True(read.GetProperty("responses").TryGetProperty("304", out _));

        var rename = paths.GetProperty("/tickets/{id}/title").GetProperty("put");
        Assert.Equal(["path id", "header If-Match", "query validateOnly"], Parameters(rename));
        var body = rename.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal(["title"], body.GetProperty("properties").EnumerateObject().Select(property => property.Name));

        var swap = paths.GetProperty("/tickets/{id}/swap").GetProperty("post");
        Assert.Equal(["path id", "header If-Match", "header Idempotency-Key", "query validateOnly"], Parameters(swap));
        Assert.Equal(["200", "204", "400", "default"], swap.GetProperty("responses").EnumerateObject().Select(response => response.Name));

        static IEnumerable<string> Parameters(System.Text.Json.JsonElement operation) =>
            operation.GetProperty("parameters").EnumerateArray().Select(parameter => $"{parameter.GetProperty("in").GetString()} {parameter.GetProperty("name").GetString()}");
    }

    private static async Task<string> Create(HttpBoards app)
    {
        var bought = await app.Send(HttpMethod.Post, "/tickets", new { Title = "old" }, headers: ["Idempotency-Key", "create"]);
        return bought.Json.GetProperty("id").GetString()!;
    }
}
