using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Boards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

/// <summary>The module for tests behind real endpoints and with a database of its own. The header <c>X-User</c> says who is signed in.</summary>
internal sealed class HttpBoards(WebApplication server, BoardApp database, Pause pause) : IAsyncDisposable
{
    public IServiceProvider Services => server.Services;

    /// <summary>What happens in the middle of a feature.</summary>
    public Func<Task> Paused { set => pause.Reached = value; }

    public static async Task<HttpBoards> Start(
        Postgres postgres, TimeProvider? clock = null, Action<DbContextOptionsBuilder>? options = null,
        Action<NpgsqlDbContextOptionsBuilder>? npgsql = null, bool openApi = false, Action<IServiceCollection>? services = null, Action<WebApplication>? use = null)
    {
        var database = await BoardApp.Start(postgres);
        var pause = new Pause();
        var server = await DataTests.Server(
            openApi,
            configure: builder =>
            {
                new RyoikiBuilder(builder.Services).UseDatabase((context, _) =>
                {
                    context.UseNpgsql(database.Connection, npgsql);
                    options?.Invoke(context);
                });
                builder.Services.Replace(ServiceDescriptor.Singleton(clock ?? TimeProvider.System));
                builder.Services.Replace(ServiceDescriptor.Singleton(pause));
                builder.Logging.ClearProviders();
                services?.Invoke(builder.Services);
            },
            use: app =>
            {
                app.Use((http, next) =>
                {
                    if (http.Request.Headers["X-User"] is [{ } user])
                    {
                        // Written as type:value, or as an ID alone.
                        var parts = user.Split(':');
                        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(parts.Length > 1 ? parts[0] : ClaimTypes.NameIdentifier, parts[^1])], "test"));
                    }

                    return next(http);
                });
                use?.Invoke(app);
                app.UseRouting();
            });
        return new HttpBoards(server, database, pause);
    }

    public Task<T> Scalar<T>(string sql) => database.Scalar<T>(sql);

    /// <param name="headers">Pairs of names and values.</param>
    public async Task<Answer> Send(HttpMethod method, string path, object? body = null, string? user = "0199a000-0000-7000-8000-00000000000a", params string[] headers)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body switch
            {
                null => null,
                HttpContent content => content,
                string json => new StringContent(json, Encoding.UTF8, "application/json"),
                _ => JsonContent.Create(body),
            },
        };
        if (user is not null)
        {
            request.Headers.Add("X-User", user);
        }

        for (var i = 0; i < headers.Length; i += 2)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(headers[i], headers[i + 1]));
        }

        using var response = await server.GetTestClient().SendAsync(request, TestContext.Current.CancellationToken);
        return await Answer.Of(response);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        await database.DisposeAsync();
    }
}

internal sealed record Answer(int Status, string Body, IReadOnlyDictionary<string, string> Headers)
{
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);

    public string? Code => Json.TryGetProperty("code", out var code) ? code.GetString() : null;

    public string? this[string header] => Headers.GetValueOrDefault(header);

    public static async Task<Answer> Of(HttpResponseMessage response) => new(
        (int)response.StatusCode,
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
        response.Headers.Concat(response.Content.Headers).ToDictionary(header => header.Key, header => string.Join(", ", header.Value), StringComparer.OrdinalIgnoreCase));

    /// <summary>What the answer says about one invalid input.</summary>
    public string? Problem(string path) => Json.TryGetProperty("errors", out var errors) && errors.TryGetProperty(path, out var found) ? found[0].GetString() : null;
}
