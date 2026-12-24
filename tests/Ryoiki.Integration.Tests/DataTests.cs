using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

using Store = IAggregateStore<Memo, MemoId>;

/// <summary>What is written can be read again, and nothing else gets in.</summary>
public sealed class DataTests(Postgres postgres)
{
    private static readonly string Id = Guid.CreateVersion7().ToString();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wrapped_instant_of_any_offset_is_stored()
    {
        await using var app = await BoardApp.Start(postgres);
        var at = new DateTimeOffset(2027, 1, 1, 2, 0, 0, TimeSpan.FromHours(2));
        var id = await Write(app, at);
        Assert.Equal(at, (await Read(app, id)).At.Value);
    }

    [Fact]
    public async Task Json_columns_keep_names_and_tell_what_is_missing()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await Write(app, DateTimeOffset.UtcNow);
        Assert.Contains("\"Tense\"", await app.Scalar<string>("SELECT detail FROM boards.memos"));

        // As an older version would have written it: enums as numbers, and nothing about what is optional.
        await Store("""{"Text":"old","Mood":1}""");
        Assert.Equal(new Detail("old", Mood.Tense), (await Read(app, id)).Detail);

        await Store("""{"Text":"new","Mood":"Calm","Tags":{"Names":["a"],"Blanks":[null,"b"]}}""");
        Assert.Equal([null, "b"], (await Read(app, id)).Detail.Tags!.Blanks!.Value);
        await Store("""{"Text":"new","Mood":"Calm","Tags":{"Names":["a"],"Blanks":null}}""");
        Assert.Null((await Read(app, id)).Detail.Tags!.Blanks);

        foreach (var corrupt in new[] { """{"Text":"x","Mood":1,"Tags":{"Names":["a",null]}}""", """{"Mood":1}""", """{"Text":null,"Mood":1}""", """{"Text":"no mood"}""", "null", "{" })
        {
            await Store(corrupt);
            await Assert.ThrowsAsync<CorruptStateException>(() => Read(app, id));
        }

        Task<object> Store(string json) => app.Scalar<object>($"UPDATE boards.memos SET detail = '{json}'");
    }

    [Fact]
    public async Task Job_arguments_that_lack_something_are_not_run_with_nulls()
    {
        await using var app = await BoardApp.Start(postgres);
        await app.In(async services =>
        {
            var remind = services.GetServices<JobDefinition>().Single(job => job.Name == "remind");
            await Assert.ThrowsAsync<JsonException>(() => remind.Run(services, "{}", Token));
            return Assert.IsType<Delivery.Done>(await remind.Run(services, """{"What":"x"}""", Token));
        });
    }

    [Theory]
    [InlineData("0.1", true)]
    [InlineData("0.10000000000000000001", false)]
    [InlineData("-79228162514264337593543950335", true)]
    public void Bounds_of_a_decimal_are_exact(string value, bool isFine) =>
        Assert.Equal(isFine, Rate.Parse(decimal.Parse(value, CultureInfo.InvariantCulture)).Succeeded);

    [Fact]
    public void Bounds_are_of_the_type_of_the_value()
    {
        Assert.True(Exact.Parse(9007199254740992).Succeeded);
        Assert.False(Exact.Parse(9007199254740993).Succeeded);

        // As a double, 0.7f is less than 0.7 and 0.1f more than 0.1.
        Assert.All([0.1f, 0.7f], value => Assert.True(Share.Parse(value).Succeeded));
        Assert.All([0.09999999f, 0.70000005f, float.NaN], value => Assert.False(Share.Parse(value).Succeeded));
        Assert.True(Little.Parse(double.MinValue).Succeeded);
    }

    [Fact]
    public async Task The_document_has_the_same_bounds()
    {
        await using var server = await Server(openApi: true);
        var document = await server.GetTestClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        Assert.Equal("9007199254740992", document.GetProperty("components").GetProperty("schemas").GetProperty("Exact").GetProperty("maximum").GetRawText());
    }

    [Fact]
    public void Messages_are_the_same_on_every_server()
    {
        var before = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            CultureInfo.CurrentCulture = culture;
            Assert.All([Message(Rate.Parse(1)), Message(Share.Parse(0)), Message(Little.Parse(1))], message => Assert.EndsWith("0.1.", message));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        static string Message<T>(Result<T> result) where T : notnull =>
            Assert.Single(Assert.IsType<Error.Validation>(result.TryGetValue(out Error? error) ? error : null).Violations).Message;
    }

    /// <summary>What reads the request before this server, such as a proxy, could go by the other one.</summary>
    [Theory]
    [InlineData("""{"count":1,"count":2}""", "count")]
    [InlineData("""{"count":1,"Count":1}""", "count")]
    [InlineData("""{"extra":{"first":"a","First":"b"}}""", "extra")]
    [InlineData("""{"moods":{"Calm":1,"Calm":2}}""", "moods")]
    public async Task A_property_that_is_given_twice_is_refused(string json, string path)
    {
        await using var server = await Server();
        var response = await server.GetTestClient().PostAsync("/readings", new StringContent(json, Encoding.UTF8, "application/json"), Token);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("errors");
        Assert.Equal([path], errors.EnumerateObject().Select(error => error.Name));
        Assert.Single(errors.GetProperty(path).EnumerateArray());
    }

    [Fact]
    public async Task Properties_given_twice_are_found_at_any_depth_and_without_effect_if_nobody_reads_them()
    {
        await using var server = await Server();
        async Task<string> Send(string url, string json) => await (await server.GetTestClient().PostAsync(
            url, new StringContent(json, Encoding.UTF8, "application/json"), Token)).Content.ReadAsStringAsync(Token);

        Assert.Contains("inner.number", await Send("/defaults/1", """{"inner":{"number":1,"number":2}}"""));
        Assert.Contains("\"1 ", await Send("/defaults/1", """{"size":3,"size":4,"unknown":1,"unknown":2}"""));
    }

    /// <summary>A host that wants a login everywhere means what does not say anything else.</summary>
    [Fact]
    public async Task Public_endpoints_stay_open_when_the_host_wants_a_login()
    {
        await using var server = await Server(needsLogin: true);
        Assert.Equal(HttpStatusCode.OK, (await server.GetTestClient().GetAsync("/survey?numbers=2", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.GetTestClient().GetAsync("/members", Token)).StatusCode);
    }

    [Fact]
    public async Task Every_kind_of_list_is_read_and_checked()
    {
        await using var server = await Server();
        var client = server.GetTestClient();
        var part = $$"""{"id":"{{Id}}","phrase":"four"}""";

        var response = await Post($$"""
            {"names":["a","bc"],"parts":[{{part}}],"cards":["{{Id}}"],"numbers":[1,2],"grid":[[1],[2,3]],"groups":[[{{part}},{{part}}]],
             "gaps":[1,null],"holes":[null,null],"phrases":["x","y","x"],"bytes":"AAAA","more":{"a":{{part}} } }
            """);
        Assert.Equal("3 4 1 3 6 8 1 2 2 3 4", await response.Content.ReadFromJsonAsync<string>(Token));
        Assert.Equal(7, await client.GetFromJsonAsync<int>("/survey?numbers=2&numbers=3&moods=calm&moods=Tense", Token));

        await Fails("names[1]", """{"names":["a",null],"cards":[]}""");
        await Fails("cards", """{"names":[]}""");
        await Fails("cards[0]", """{"names":[],"cards":[null]}""");
        await Fails("cards[0]", $$"""{"names":[],"cards":["{{Guid.Empty}}"]}""");
        await Fails("parts[0]", """{"names":[],"cards":[],"parts":[null]}""");
        await Fails("parts[0].id", """{"names":[],"cards":[],"parts":[{"phrase":"x"}]}""");
        await Fails("groups[0][0]", """{"names":[],"cards":[],"groups":[[null]]}""");
        await Fails("more", """{"names":[],"cards":[],"more":{"a":{"phrase":"x"}}}""");
        await Fails("more", $$"""{"names":[],"cards":[],"more":{"a":{"id":"{{Id}}","phrase":null} } }""");

        await Fails("more", """{"names":[],"cards":[],"more":{"a":null}}""");
        await Fails("index", """{"names":[],"cards":[],"index":{"a":["b",null]}}""");
        await Fails("index", """{"names":[],"cards":[],"index":{"a":null}}""");
        await Fails("rows", """{"names":[],"cards":[],"rows":[{"a":null}]}""");
        await Fails("rows", """{"names":[],"cards":[],"rows":[null]}""");
        await Fails("box", """{"names":[],"cards":[],"box":{"labels":[null]}}""");
        Assert.Equal(HttpStatusCode.OK, (await Post(
            """{"names":[],"cards":[],"blanks":{"a":null},"index":{"a":["b"]},"rows":[{"a":"b"}],"box":{"labels":["a"],"notes":[null]}}""")).StatusCode);

        Task<HttpResponseMessage> Post(string json) =>
            client.PostAsync("/survey", new StringContent(json, Encoding.UTF8, "application/json"), Token);

        async Task Fails(string path, string json)
        {
            var response = await Post(json);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{json} gave {response.StatusCode}");
            Assert.Equal([path], (await response.Json()).GetProperty("errors").EnumerateObject().Select(error => error.Name));
        }
    }

    [Theory]
    [InlineData(200, """{"names":[],"cards":[],"\ud800":1}""")]
    [InlineData(200, """{"\ud800":1,"names":[],"cards":[]}""")]
    [InlineData(400, """{"names":[],"cards":[],"more":{"\ud800":null}}""")]
    [InlineData(400, """{"names":["\u0000"],"cards":[]}""")]
    [InlineData(400, """{"names":[],"cards":[],"phrases":["a\u0000"]}""")]
    [InlineData(400, """{"names":[],"cards":[],"slow":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab"}""")]
    [InlineData(400, """{"names":[],"cards":[],"labels":{"a":"\u0000"}}""")]
    [InlineData(400, """{"names":[],"cards":[],"labels":{"\u0000":"a"}}""")]
    [InlineData(400, """{"names":[],"cards":[],"notes":[null,"\u0000"]}""")]
    [InlineData(200, """{"names":[],"cards":[],"notes":[null,"a"],"labels":{"a":"b"}}""")]
    public async Task Hostile_text_is_never_a_server_error(int status, string json)
    {
        await using var server = await Server();
        var response = await server.GetTestClient().PostAsync("/survey", new StringContent(json, Encoding.UTF8, "application/json"), Token);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Theory]
    [InlineData("price", "1.5", "1.5")]
    [InlineData("price", "1,5", null)]
    [InlineData("price", "1.5-", null)]
    [InlineData("number", "-1.5e3", "-1500")]
    [InlineData("number", "1,500.5", null)]
    [InlineData("number", "NaN", null)]
    [InlineData("number", "Infinity", null)]
    [InlineData("number", "1e999", null)]
    [InlineData("ratio", "0.5", "0.5")]
    [InlineData("ratio", "NaN", null)]
    [InlineData("ratio", "-1e999", null)]
    [InlineData("count", "-5", "-5")]
    [InlineData("count", " 5", null)]
    [InlineData("at", "2027-01-01T12:00:00Z", "2027-01-01T12:00:00.0000000+00:00")]
    [InlineData("at", "2027-01-01T12:00-05:30", "2027-01-01T12:00:00.0000000-05:30")]
    [InlineData("at", "2027-01-01T12:00:00", null)]
    [InlineData("at", "2027-01-01", null)]
    [InlineData("at", "12:00", null)]
    [InlineData("moment", "2027-01-01T12:00:00", null)]
    [InlineData("day", "2027-02-01", "2027-02-01")]
    [InlineData("day", "02/01/2027", null)]
    [InlineData("time", "12:30", "12:30:00.0000000")]
    [InlineData("time", "1:30 PM", null)]
    [InlineData("wait", "1.00:00:00", "1.00:00:00")]
    [InlineData("wait", "24:00:00", null)]
    [InlineData("wait", "30", null)]
    [InlineData("mood", "tense", "Tense")]
    [InlineData("mood", "Calm, Tense", null)]
    [InlineData("mood", "1", null)]
    public async Task Text_means_the_same_in_the_query_and_in_the_body(string name, string text, string? expected)
    {
        await using var server = await Server();
        var client = server.GetTestClient();
        await Check(await client.PostAsync($"/readings?{name}={Uri.EscapeDataString(text)}", null, Token));
        await Check(await client.PostAsync("/readings", Json($$"""{"{{name}}":{{JsonSerializer.Serialize(text)}}}"""), Token));

        async Task Check(HttpResponseMessage response)
        {
            var answer = await response.Content.ReadAsStringAsync(Token);
            if (expected is null)
            {
                Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} {answer}");
                Assert.Equal([name], (await response.Json()).GetProperty("errors").EnumerateObject().Select(error => error.Name));
            }
            else
            {
                Assert.Equal(expected, JsonSerializer.Deserialize<string>(answer));
            }
        }
    }

    [Theory]
    [InlineData("""{"number":1e999}""", null)]
    [InlineData("""{"ratio":-1e999}""", null)]
    [InlineData("""{"numbers":[1,null,1e999]}""", null)]
    [InlineData("""{"numbers":[1,null,"2.5"]}""", "3")]
    [InlineData("""{"series":{"2027-01-01T00:00:00Z":1.5}}""", "1")]
    [InlineData("""{"series":{"2027-01-01T00:00:00":1.5}}""", null)]
    [InlineData("""{"series":{"2027-01-01T00:00:00Z":1e999}}""", null)]
    [InlineData("""{"moods":{"Tense":1,"calm":2}}""", "2")]
    [InlineData("""{"moods":{"Calm,Tense":1}}""", null)]
    [InlineData("""{"access":"Read, Write"}""", "Read, Write")]
    [InlineData("""{"extra":{"first":"a","second":"b"}}""", "Extra { First = a, Second = b }")]
    [InlineData("""{"extra":{"second":"b"}}""", null)]
    public async Task What_is_read_as_a_whole_is_as_strict(string json, string? expected)
    {
        await using var server = await Server();
        var response = await server.GetTestClient().PostAsync("/readings", Json(json), Token);
        var answer = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.StatusCode == (expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK), $"{(int)response.StatusCode} {answer}");
        Assert.Equal(expected, expected is null ? null : JsonSerializer.Deserialize<string>(answer));
    }

    [Fact]
    public async Task What_a_request_leaves_out_gets_its_default()
    {
        await using var server = await Server();
        var client = server.GetTestClient();
        const string rest = "1.10 -2.5E+30 -9223372036854775808 0.1 ' True";

        Assert.Equal($"5 na\"me Tense Tense {rest}  ", await Post("/defaults/5", "{}"));
        Assert.Equal($"5 a Calm Calm {rest}  ", await Post("/defaults/5?sort=a&mood=calm&other=calm", "{}"));
        Assert.Equal($"5 - Tense - {rest} 1 Inner {{ Number = 7, Text = x }}", await Post("/defaults/5", """{"sort":null,"other":null,"none":1,"inner":{"text":"x"}}"""));

        Assert.Equal("0001-01-01 Infinity", await client.GetFromJsonAsync<string>("/defaults", Token));

        // A default is for what is missing, not for what is wrong.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/defaults/5", Json("""{"mood":null}"""), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/defaults/5", Json("""{"inner":{"number":null}}"""), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/defaults/5?rate=x", null, Token)).StatusCode);

        async Task<string?> Post(string url, string json) =>
            await (await client.PostAsync(url, Json(json), Token)).Content.ReadFromJsonAsync<string>(Token);
    }

    [Fact]
    public async Task OpenApi_does_not_require_what_has_a_default()
    {
        await using var server = await Server(openApi: true);
        var document = await (await server.GetTestClient().GetAsync("/openapi/v1.json", Token)).Json();
        var body = document.GetProperty("paths").GetProperty("/defaults/{size}").GetProperty("post").GetProperty("requestBody");
        Assert.False(body.TryGetProperty("required", out var required) && required.GetBoolean());
        Assert.False(Requires(body.GetProperty("content").GetProperty("application/json").GetProperty("schema")));
        Assert.False(Requires(document.GetProperty("components").GetProperty("schemas").GetProperty("DefaultsInner")));

        static bool Requires(JsonElement schema) => schema.TryGetProperty("required", out var names) && names.GetArrayLength() > 0;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    internal static async Task<WebApplication> Server(
        bool openApi = false, bool needsLogin = false, Action<WebApplicationBuilder>? configure = null, Action<WebApplication>? use = null, string prefix = "")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        FeatureEndpoints.AddServices(builder.Services);
        builder.Services.AddOpenApi(options => options.AddRyoiki());
        BoardsModule.ConfigureServices(builder.Services);
        new RyoikiBuilder(builder.Services).UseDatabase((options, _) => options.UseNpgsql("Host=nowhere")).ConfigureWorkers(options => options.Enabled = false);
        if (needsLogin)
        {
            builder.Services.AddAuthentication("token").AddBearerToken("token");
            builder.Services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder("token").RequireAuthenticatedUser().Build());
        }

        configure?.Invoke(builder);
        var app = builder.Build();
        use?.Invoke(app);
        if (needsLogin)
        {
            app.UseAuthentication().UseAuthorization();
        }

        BoardsModule.MapEndpoints(prefix == "" ? app : app.MapGroup(prefix));
        if (openApi)
        {
            app.MapOpenApi();
        }

        await app.StartAsync(Token);
        return app;
    }

    private static async Task<MemoId> Write(BoardApp app, DateTimeOffset at)
    {
        var id = MemoId.New();
        var saved = await app.In(async services =>
        {
            Assert.True(Moment.Parse(at).TryGetValue(out Moment? moment));
            services.GetRequiredService<Store>().Add(Memo.Write(id, moment, new Detail("text", Mood.Tense)));
            return await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        });
        Assert.True(saved.Succeeded);
        return id;
    }

    private static Task<Memo.Written> Read(BoardApp app, MemoId id) => app.In(async services =>
        Assert.IsType<Memo.Written>(await services.GetRequiredService<Store>().Find(id, Token)));
}
