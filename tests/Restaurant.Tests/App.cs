using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Restaurant.Floor;
using Restaurant.Guests;
using Restaurant.Reservations;
using Ryoiki.EntityFrameworkCore;
using Ryoiki.Testing;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Restaurant.Tests.Postgres))]

namespace Restaurant.Tests;

/// <summary>One server for the whole run. Every test gets its own database on it, migrated once and then copied.</summary>
public sealed class Postgres : IAsyncLifetime
{
    private const string Template = "restaurant_template";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18.3").Build();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await using (var app = new App(For(Template)))
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<FloorDb>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<GuestsDb>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<ReservationsDb>().Database.MigrateAsync();
        }

        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>An empty restaurant. Tests add the tables and guests they need.</summary>
    public async Task<App> Open(Action<IServiceCollection>? services = null)
    {
        var name = $"restaurant_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var command = source.CreateCommand($"CREATE DATABASE {name} TEMPLATE {Template}");
        await command.ExecuteNonQueryAsync();
        return new App(For(name), services);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private string For(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database }.ConnectionString;
}

/// <summary>The sample host with a clock that tests set, and workers that they run by hand.</summary>
public sealed class App(string connection, Action<IServiceCollection>? services = null) : WebApplicationFactory<Program>
{
    /// <summary>Noon, long before the restaurant opens.</summary>
    public static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly NpgsqlDataSource _source = NpgsqlDataSource.Create(connection);

    /// <summary>
    /// Goes on a little whenever someone looks at it. What is queued has an order by its time, and without this everything would happen in the
    /// same moment.
    /// </summary>
    public FakeTimeProvider Clock { get; } = new(Start) { AutoAdvanceAmount = TimeSpan.FromMicroseconds(1) };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A time on the first evening, or on a later one.</summary>
    public static DateTimeOffset At(int hour, int minute = 0, int day = 0) => new(2027, 1, 1 + day, hour, minute, 0, TimeSpan.Zero);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:restaurant", connection);
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureTestServices(all =>
        {
            all.Replace(ServiceDescriptor.Singleton(new WorkerOptions { Enabled = false, Jitter = 0 }));
            all.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services?.Invoke(all);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
        await using var pooled = new NpgsqlConnection(connection);
        NpgsqlConnection.ClearPool(pooled);
    }

    /// <summary>Someone who is not signed in.</summary>
    public HttpClient Stranger() => CreateClient();

    public HttpClient Staff()
    {
        var client = Stranger();
        client.DefaultRequestHeaders.Add("X-User", $"{Guid.NewGuid()}");
        client.DefaultRequestHeaders.Add("X-Role", "staff");
        return client;
    }

    public async Task<HttpClient> Guest(string name = "Alice")
    {
        var client = Stranger();
        client.DefaultRequestHeaders.Add("X-User", $"{Guid.NewGuid()}");
        (await client.PostAsJsonAsync("/guests/me", new { name, email = $"{name}@example.com" }, Token)).EnsureSuccessStatusCode();
        return client;
    }

    public async Task<Guid> Table(string label, int seats) =>
        (await (await Staff().PostAsJsonAsync("/tables", new { label, seats }, Token)).Read()).GetProperty("id").GetGuid();

    /// <summary>Lets time pass, with everything that is due on the way.</summary>
    public Task Until(DateTimeOffset time) => Services.RunUntil(
        time, next => Clock.Advance(next - Clock.GetUtcNow() is { Ticks: > 0 } left ? left : TimeSpan.Zero), Token);

    public Task Settle() => Services.RunDueWork(Token);

    /// <summary>Reads the database directly, so tests do not trust the mapping they are testing.</summary>
    public async Task<T> Scalar<T>(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        return await command.ExecuteScalarAsync(Token) is T value ? value : default!;
    }

    public Task<string> State(Guid reservation) => Scalar<string>($"SELECT state FROM reservations.reservations WHERE id = '{reservation}'");

    public Task<Guid> TableOf(Guid reservation) => Scalar<Guid>($"SELECT \"table\" FROM reservations.reservations WHERE id = '{reservation}'");

    /// <summary>What has failed, for good or until it is tried again. Usually nothing should: a deadline that comes too late is skipped.</summary>
    public async Task<string> Failures() => await Scalar<string>(
        """
        SELECT string_agg(name || ': ' || failure, E'\n') FROM (
            SELECT name, failure, done_at FROM reservations.jobs UNION ALL
            SELECT name, failure, done_at FROM reservations.outbox UNION ALL
            SELECT name, failure, done_at FROM guests.jobs) work
        WHERE done_at IS NULL AND failure IS NOT NULL
        """) ?? "";
}

/// <summary>What guests and staff do over HTTP.</summary>
public static class Requests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static Task<HttpResponseMessage> TryBook(this HttpClient guest, DateTimeOffset startsAt, int party = 2) =>
        guest.PostAsJsonAsync("/reservations", new { startsAt, party }, Token);

    public static async Task<Guid> Hold(this HttpClient guest, DateTimeOffset startsAt, int party = 2) =>
        (await (await guest.TryBook(startsAt, party)).Read()).GetProperty("id").GetGuid();

    public static async Task<Guid> Book(this HttpClient guest, DateTimeOffset startsAt, int party = 2)
    {
        var id = await guest.Hold(startsAt, party);
        (await guest.Do(id, "confirm")).EnsureSuccessStatusCode();
        return id;
    }

    public static Task<HttpResponseMessage> Do(this HttpClient client, Guid reservation, string what) =>
        client.PostAsync($"/reservations/{reservation}/{what}", null, Token);

    public static Task<HttpResponseMessage> Move(this HttpClient client, Guid reservation, DateTimeOffset startsAt, EntityTagHeaderValue? seen = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/reservations/{reservation}/time") { Content = JsonContent.Create(new { startsAt }) };
        if (seen is not null)
        {
            request.Headers.IfMatch.Add(seen);
        }

        return client.SendAsync(request, Token);
    }

    public static async Task Wait(this HttpClient guest, int party = 2, string from = "17:00", string until = "21:00", string evening = "2027-01-01") =>
        (await guest.PostAsJsonAsync("/waitlist", new { evening, party, from, until }, Token)).EnsureSuccessStatusCode();

    public static Task<HttpResponseMessage> WalkIn(this HttpClient staff, Guid table, int party = 2) =>
        staff.PostAsJsonAsync("/walk-ins", new { table, name = "Someone", party }, Token);

    /// <summary>The latest first.</summary>
    public static async Task<IReadOnlyList<string>> Messages(this HttpClient guest) =>
        [.. (await (await guest.GetAsync("/guests/me/messages?size=100", Token)).Read()).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("text").GetString()!)];

    public static async Task<JsonElement> Reservation(this HttpClient guest) =>
        (await (await guest.GetAsync("/reservations", Token)).Read()).GetProperty("items").EnumerateArray().Single();

    public static async Task<JsonElement> Read(this HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);

    public static async Task ShouldBe(this HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal((status, code), (response.StatusCode, problem.GetProperty("code").GetString()));
    }
}
