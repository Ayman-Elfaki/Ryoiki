using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;

namespace Ryoiki.Integration.Tests;

/// <summary>What MapRyoikiOperations answers.</summary>
public sealed class OperationsTests(Postgres postgres)
{
    private const string Dead = "/ops/billing/events/dead";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("GET", "/ops/queues")]
    [InlineData("GET", Dead)]
    [InlineData("GET", $"{Dead}/groups")]
    [InlineData("POST", $"{Dead}/retry")]
    [InlineData("POST", $"{Dead}/discard")]
    [InlineData("POST", $"{Dead}/0199a000-0000-7000-8000-000000000001/retry")]
    [InlineData("GET", "/ops/nowhere/jobs/dead")]
    public async Task Only_those_who_the_policy_allows_get_an_answer(string verb, string path)
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        foreach (var client in new[] { shop.For(null), shop.For(Guid.NewGuid()), shop.For(Guid.NewGuid(), "manager") })
        {
            // Also with a body that is wrong, because nobody else needs to know what would be right.
            using var request = new HttpRequestMessage(new(verb), path) { Content = verb == "POST" ? JsonContent.Create(new { Nonsense = true }) : null };
            var response = await client.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("forbidden", (await response.Json()).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_policy_that_needs_to_know_who_it_is_refuses_strangers()
    {
        await using var server = await DataTests.Server(use: app => app.MapRyoikiOperations<OnlyOneBoard>("ops"));
        Assert.Equal(HttpStatusCode.Forbidden, (await server.GetTestClient().GetAsync("/ops/queues", Token)).StatusCode);
    }

    [Fact]
    public async Task They_can_need_a_login_like_any_other_endpoint()
    {
        await using var server = await DataTests.Server(needsLogin: true, use: app => app.MapRyoikiOperations<Everyone>("ops").RequireAuthorization());
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.GetTestClient().GetAsync("/ops/queues", Token)).StatusCode);
    }

    [Fact]
    public async Task They_are_not_in_the_OpenApi_document()
    {
        await using var server = await DataTests.Server(openApi: true, use: app => app.MapRyoikiOperations<Everyone>("ops"));
        Assert.DoesNotContain("/ops", await server.GetTestClient().GetStringAsync("/openapi/v1.json", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dead_work_is_listed_counted_tried_again_and_discarded()
    {
        await using var shop = await Broken(3);
        var client = shop.For(Guid.NewGuid(), "staff");

        var queues = await Read(client, "/ops/queues");
        Assert.Equal(
            ["billing.jobs", "billing.outbox", "catalog.jobs", "catalog.outbox", "orders.jobs", "orders.jobs.bulk", "orders.jobs.mail", "orders.outbox"],
            queues.EnumerateArray().Select(queue => $"{queue.GetProperty("module")}.{queue.GetProperty("queue")}").Order(StringComparer.Ordinal));
        var billing = queues.EnumerateArray().Single(queue => queue.GetProperty("module").GetString() == "billing" && queue.GetProperty("queue").GetString() == "outbox");
        Assert.Equal((3, 0), (billing.GetProperty("dead").GetInt32(), billing.GetProperty("waiting").GetInt32()));

        var response = await client.GetAsync($"{Dead}?size=2&withTotal=true&name=billing.payment-received", Token);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var page = await response.Json();
        Assert.Equal((2, 3), (page.GetProperty("items").GetArrayLength(), page.GetProperty("total").GetInt32()));
        var rest = await Read(client, $"{Dead}?size=2&name=billing.payment-received&cursor={page.GetProperty("next").GetString()}");
        var last = Assert.Single(rest.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid();
        Assert.Equal(1, (await Read(client, $"{Dead}?ids={last}&ids={Guid.NewGuid()}")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await Read(client, $"{Dead}?until={Uri.EscapeDataString($"{ShopApp.Start:O}")}")).GetProperty("items").GetArrayLength());

        // The same moment, seen from further east. PostgreSQL only takes UTC.
        var start = Uri.EscapeDataString("2027-01-01T15:00:00+03:00");
        Assert.Equal(3, (await Read(client, $"{Dead}?since={start}")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await Read(client, $"{Dead}?until={start}")).GetProperty("items").GetArrayLength());
        Assert.Equal(0, await Count(client, "discard", new { until = "2027-01-01T15:00:00+03:00" }));

        var group = Assert.Single((await Read(client, $"{Dead}/groups")).EnumerateArray());
        Assert.Equal(("payment.too_low", 3), (group.GetProperty("kind").GetString(), group.GetProperty("count").GetInt32()));
        Assert.Equal(0, (await Read(client, "/ops/billing/jobs/dead/groups")).GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"{Dead}/{last}/retry", null, Token)).StatusCode);
        Assert.Equal(2, await Count(client, "discard", new { kind = "payment.too_low" }));
        Assert.Equal(0, await Count(client, "retry", new { kind = "payment.too_low" }));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(1, await Count(client, "retry", new { ids = new[] { last } }));
    }

    [Fact]
    public async Task Recurring_jobs_are_listed_paused_resumed_and_run_at_once()
    {
        await using var shop = await Broken(0);
        var client = shop.For(Guid.NewGuid(), "staff");
        const string schedules = "/ops/orders/schedules";
        var next = new DateTimeOffset(2027, 1, 2, 3, 0, 0, TimeSpan.Zero);

        var job = Assert.Single((await Read(client, schedules)).EnumerateArray());
        Assert.Equal(("expire-drafts", "0 3 * * *", next), (job.GetProperty("job").GetString(), job.GetProperty("cron").GetString(), job.GetProperty("next").GetDateTimeOffset()));
        Assert.Equal(0, (await Read(client, "/ops/billing/schedules")).GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, await Post("expire-drafts/pause"));
        Assert.Equal(JsonValueKind.Null, (await Read(client, schedules))[0].GetProperty("next").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, await Post("expire-drafts/trigger"));
        Assert.Equal(HttpStatusCode.Conflict, await Post("expire-drafts/trigger"));
        await shop.Services.RunDueWork(Token);
        Assert.Equal(ShopApp.Start, (await Read(client, schedules))[0].GetProperty("lastDone").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.NoContent, await Post("expire-drafts/resume"));
        Assert.Equal(next, (await Read(client, schedules))[0].GetProperty("next").GetDateTimeOffset());

        Assert.Equal(HttpStatusCode.NotFound, await Post("send-receipt/pause"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ops/nothing/schedules", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await shop.For(Guid.NewGuid()).PostAsync($"{schedules}/expire-drafts/pause", null, Token)).StatusCode);

        async Task<HttpStatusCode> Post(string what) => (await client.PostAsync($"{schedules}/{what}", null, Token)).StatusCode;
    }

    /// <summary>Whatever is unclear about a request must not mean more than was meant.</summary>
    [Theory]
    [InlineData("discard", "{}")]
    [InlineData("retry", "{}")]
    [InlineData("discard", "")]
    [InlineData("discard", "null")]
    [InlineData("discard", "[]")]
    [InlineData("discard", "{")]
    [InlineData("discard", """{ "name": null }""")]
    [InlineData("discard", """{ "name": "billing.payment-received", "knid": "other" }""")]
    [InlineData("discard", """{ "name": "other", "name": "billing.payment-received" }""")]
    [InlineData("discard", """{ "until": "2099-01-01T00:00:00" }""")]
    [InlineData("discard", """{ "name": "\u0000" }""")]
    [InlineData("discard", """{ "until": "2099-01-01T00:00:00Z" }""", "text/plain")]
    [InlineData("{id}/retry", """{ "payload": {} }""")]
    [InlineData("{id}/retry", """{ "payload": null }""")]
    [InlineData("{id}/retry", """{ "paylod": {} }""")]
    [InlineData("{id}/retry", "{}")]
    [InlineData("{id}/retry", """{ "payload": {} }""", "text/plain")]
    public async Task What_is_unclear_is_refused(string what, string body, string type = "application/json")
    {
        await using var shop = await Broken(1);
        var client = shop.For(Guid.NewGuid(), "staff");
        var id = (await Read(client, Dead)).GetProperty("items")[0].GetProperty("id").GetGuid();

        var response = await client.PostAsync($"{Dead}/{what.Replace("{id}", $"{id}", StringComparison.Ordinal)}", new StringContent(body, Encoding.UTF8, type), Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation", (await response.Json()).GetProperty("code").GetString());
        Assert.Equal(1L, await shop.Scalar<long>("SELECT count(*) FROM billing.outbox WHERE dead_at IS NOT NULL AND attempts = 1"));
    }

    [Theory]
    [InlineData($"{Dead}?since=yesterday", HttpStatusCode.BadRequest)]
    [InlineData($"{Dead}?ids=1", HttpStatusCode.BadRequest)]
    [InlineData($"{Dead}?cursor=x", HttpStatusCode.BadRequest)]
    [InlineData($"{Dead}?size=many", HttpStatusCode.BadRequest)]
    [InlineData($"{Dead}/groups?until=tomorrow", HttpStatusCode.BadRequest)]
    [InlineData("/ops/nowhere/events/dead", HttpStatusCode.NotFound)]
    [InlineData("/ops/billing/others/dead", HttpStatusCode.NotFound)]
    public async Task What_cannot_be_read_is_refused(string path, HttpStatusCode expected)
    {
        await using var shop = new ShopApp(await postgres.CreateDatabase());
        Assert.Equal(expected, (await shop.For(Guid.NewGuid(), "staff").GetAsync(path, Token)).StatusCode);
    }

    /// <summary>A shop with orders that someone has paid too little for.</summary>
    private async Task<ShopApp> Broken(int orders)
    {
        var shop = new ShopApp(await postgres.CreateDatabase(), workers: options => options.MaxAttempts = 1);
        var client = shop.For(Guid.NewGuid());
        for (var i = 0; i < orders; i++)
        {
            var order = await client.OpenAndPlace();
            await shop.Services.RunDueWork(Token);
            (await client.Pay(order, 1)).EnsureSuccessStatusCode();
            await shop.Services.RunDueWork(Token);
        }

        return shop;
    }

    private static async Task<JsonElement> Read(HttpClient client, string path) =>
        await (await client.GetAsync(path, Token)).EnsureSuccessStatusCode().Json();

    private static async Task<int> Count(HttpClient client, string what, object filter) =>
        (await (await client.PostAsJsonAsync($"{Dead}/{what}", filter, Token)).EnsureSuccessStatusCode().Json()).GetProperty("count").GetInt32();
}

file sealed class Everyone : IPolicy
{
    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(true);
}

file sealed class OnlyOneBoard : IPolicy
{
    private static readonly BoardId _one = BoardId.New();

    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(user.Id<BoardId>() == _one);
}
