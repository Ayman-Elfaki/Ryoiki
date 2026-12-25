using System.Collections.Concurrent;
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
using Ryoiki.EntityFrameworkCore;
using Shop.Billing;
using Shop.Catalog;
using Shop.Orders;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Ryoiki.Integration.Tests.Postgres))]

namespace Ryoiki.Integration.Tests;

/// <summary>One server for the whole run. Every test gets its own database on it, migrated once and then copied.</summary>
public sealed class Postgres : IAsyncLifetime
{
    private const string Template = "shop_template";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18.3").Build();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await using (var shop = new ShopApp(For(Template)))
        {
            await using var scope = shop.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OrdersDb>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<BillingDb>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<CatalogDb>().Database.MigrateAsync();
        }

        NpgsqlConnection.ClearAllPools();
    }

    public async Task<string> CreateDatabase()
    {
        var name = $"shop_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var command = source.CreateCommand($"CREATE DATABASE {name} TEMPLATE {Template}");
        await command.ExecuteNonQueryAsync();
        return For(name);
    }

    /// <summary>Closes the idle connections of an app that is done. The server allows 100 for all tests together.</summary>
    public static void Release(string connection)
    {
        using var pooled = new NpgsqlConnection(connection);
        NpgsqlConnection.ClearPool(pooled);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private string For(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = database }.ConnectionString;
}

/// <summary>The sample host with a fake clock, its workers driven by hand, and its SQL recorded.</summary>
public sealed class ShopApp(string connection, FakeTimeProvider? clock = null, Action<WorkerOptions>? workers = null,
    Action<IServiceCollection>? services = null)
    : WebApplicationFactory<Program>
{
    public static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Beside the connections of the app, so that looking at the database does not disturb them.</summary>
    private readonly NpgsqlDataSource _source = NpgsqlDataSource.Create(connection);

    public string Connection { get; } = connection;

    public FakeTimeProvider Clock { get; } = clock ?? new FakeTimeProvider(Start);

    public SqlLog Sql { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:shop", Connection);
        builder.ConfigureLogging(logging => logging.ClearProviders().AddProvider(Sql)
            .AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Information));
        builder.ConfigureTestServices(all =>
        {
            var options = new WorkerOptions { Enabled = false };
            workers?.Invoke(options);
            all.Replace(ServiceDescriptor.Singleton(options));
            all.Replace(ServiceDescriptor.Singleton<TimeProvider>(options.Enabled ? TimeProvider.System : Clock));
            services?.Invoke(all);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
        Postgres.Release(Connection);
    }

    public async Task In(Func<IServiceProvider, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    public async Task<T> In<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Reads the database directly, so tests do not trust the mapping they are testing.</summary>
    public async Task<T> Scalar<T>(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        return await command.ExecuteScalarAsync() is T value ? value : default!;
    }

    public async Task<int> Execute(string sql)
    {
        await using var command = _source.CreateCommand(sql);
        return await command.ExecuteNonQueryAsync();
    }

    public HttpClient For(Guid? user, string? role = null)
    {
        var client = CreateClient();
        if (role is not null)
        {
            client.DefaultRequestHeaders.Add("X-Role", role);
        }

        if (user is { } id)
        {
            client.DefaultRequestHeaders.Add("X-User", id.ToString());
        }

        return client;
    }
}

public sealed class SqlLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _commands = new();

    public IReadOnlyList<string> Commands => [.. _commands];

    public void Clear() => _commands.Clear();

    public ILogger CreateLogger(string categoryName) => categoryName.EndsWith("Database.Command", StringComparison.Ordinal)
        ? this
        : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (formatter(state, exception) is var text && text.Contains("Executed DbCommand", StringComparison.Ordinal))
        {
            _commands.Enqueue(text);
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>What a customer does over HTTP.</summary>
public static class Requests
{
    public static async Task<Guid> Open(this HttpClient client) =>
        (await client.PostAsJsonAsync("/orders", new { shipTo = new { street = "Main St 1", city = "Berlin" } })).EnsureSuccessStatusCode() is var response
            ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid()
            : default;

    public static Task<HttpResponseMessage> AddLine(this HttpClient client, Guid order, string sku, int quantity = 1, decimal price = 10) =>
        client.PostAsJsonAsync($"/orders/{order}/lines", new { lines = new[] { new { sku, quantity, price } } });

    public static Task<HttpResponseMessage> Place(this HttpClient client, Guid order) => client.PostAsync($"/orders/{order}/place", null);

    public static async Task<Guid> OpenAndPlace(this HttpClient client, decimal price = 10)
    {
        var order = await client.Open();
        (await client.AddLine(order, "A-1", price: price)).EnsureSuccessStatusCode();
        (await client.Place(order)).EnsureSuccessStatusCode();
        return order;
    }

    public static async Task<HttpResponseMessage> Pay(this HttpClient client, Guid order, decimal amount = 10, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new { order, amount }),
            Headers = { { "Idempotency-Key", key ?? $"{Guid.NewGuid()}" } },
        };
        return await client.SendAsync(request);
    }

    public static async Task<JsonElement> Json(this HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();
}
