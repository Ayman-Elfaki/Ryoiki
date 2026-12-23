using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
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

    private static async Task<WebApplication> Server()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        FeatureEndpoints.AddServices(builder.Services);
        BoardsModule.ConfigureServices(builder.Services);
        new RyoikiBuilder(builder.Services).UseDatabase((_, _) => { }).ConfigureWorkers(options => options.Enabled = false);
        var app = builder.Build();
        BoardsModule.MapEndpoints(app);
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
