using System.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace Ryoiki.Benchmarks;

/// <summary>One PostgreSQL server for the whole run. Each host gets a database of its own on it.</summary>
internal static class Server
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(async () =>
    {
        var container = new PostgreSqlBuilder("postgres:18.3").Build();
        await container.StartAsync();
        return container;
    });

    public static async Task<string> CreateDatabase()
    {
        var server = (await Container.Value).GetConnectionString();
        var name = $"bench_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(server);
        await using var command = source.CreateCommand($"CREATE DATABASE {name}");
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }

    public static async Task Stop()
    {
        if (Container.IsValueCreated)
        {
            await (await Container.Value).DisposeAsync();
        }
    }
}

/// <summary>Counts what is sent to the database, which does not depend on how busy the computer is.</summary>
internal sealed class SqlCounter : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return new(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return new(result);
    }
}

/// <summary>The module in a host, with a database if it needs one.</summary>
internal sealed class BenchHost : IAsyncDisposable
{
    private readonly string _connection;

    private BenchHost(string connection, WebApplication app) => (_connection, App) = (connection, app);

    public WebApplication App { get; }

    public SqlCounter Sql { get; } = new();

    /// <summary>What was handled in this process before this host.</summary>
    public int Offset { get; set; }

    public static async Task<BenchHost> Create(bool hasDatabase = true, Action<WorkerOptions>? workers = null, bool retries = false)
    {
        var connection = hasDatabase ? await Server.CreateDatabase() : "Host=nowhere";
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        FeatureEndpoints.AddServices(builder.Services);
        BenchModule.ConfigureServices(builder.Services);
        BenchHost? host = null;
        new RyoikiBuilder(builder.Services)
            .UseDatabase((options, _) => options.UseNpgsql(connection, npgsql => (retries ? npgsql.EnableRetryOnFailure() : npgsql).CommandTimeout(30)).AddInterceptors(host!.Sql))
            .ConfigureWorkers(options =>
            {
                options.Enabled = false;
                workers?.Invoke(options);
            });
        var app = builder.Build();
        BenchModule.MapEndpoints(app);
        host = new BenchHost(connection, app);
        if (hasDatabase)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BenchDb>().Database.EnsureCreatedAsync();
        }

        return host;
    }

    public async Task<T> In<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task<long> Execute(string sql)
    {
        await using var source = NpgsqlDataSource.Create(_connection);
        await using var command = source.CreateCommand(sql);
        command.CommandTimeout = 300;
        return await command.ExecuteScalarAsync() is long value ? value : 0;
    }

    /// <summary>Starts the workers, but no web server.</summary>
    public async Task StartWorkers()
    {
        foreach (var worker in Workers)
        {
            await worker.StartAsync(CancellationToken.None);
        }
    }

    public Task StopWorkers() => Task.WhenAll(Workers.Select(worker => worker.StopAsync(CancellationToken.None)));

    public async ValueTask DisposeAsync() => await App.DisposeAsync();

    private IEnumerable<IHostedService> Workers => App.Services.GetServices<IHostedService>()
        .Where(service => service.GetType().Assembly == typeof(ModuleDbContext).Assembly);
}
