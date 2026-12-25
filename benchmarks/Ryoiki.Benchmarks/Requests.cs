using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Benchmarks;

/// <summary>Everything between routing and the network: reading the request, the pipeline of the feature and writing the response.</summary>
public class Requests
{
    private static readonly string Id = "0199a000-0000-7000-8000-000000000001";

    private BenchHost _host = null!;
    private Dictionary<string, RouteEndpoint> _endpoints = null!;
    private byte[] _flat = null!;
    private byte[] _wide = null!;
    private byte[] _nested = null!;
    private byte[] _whole = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _host = await BenchHost.Create(hasDatabase: false);
        _endpoints = ((IEndpointRouteBuilder)_host.App).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .ToDictionary(endpoint => endpoint.RoutePattern.RawText!);
        _flat = Json(new { name = "Apples", amount = 3, comment = "Not too green, please", urgent = true });
        _wide = Json(new
        {
            firstName = "Ada", lastName = "Lovelace", street = "Main St 1", city = "Berlin", country = "Germany", postalCode = "10115", phone = "030", mail = "ada@example.com",
            age = 1, height = 2, weight = 3, floor = 4, rooms = 5, windows = 6, doors = 7, year = 1815, hasDog = true, hasCat = false, hasCar = true, hasBike = false,
            income = 10.5m, rent = 7.25m, reference = Guid.CreateVersion7(), agent = Guid.CreateVersion7(),
        });
        _nested = Json(new
        {
            id = Id,
            lines = Enumerable.Range(1, 20).Select(number => new { label = $"Line {number}", amount = number, price = number * 1.5m }),
            tags = new[] { "one", "two", "three" },
        });
        _whole = Json(new { groups = Enumerable.Range(1, 5).ToDictionary(number => $"group{number}", _ => new[] { "a", "b", "c" }), name = "all" });
        foreach (var run in new[] { Get, Flat, Wide, Nested, Whole })
        {
            await run();
        }
    }

    [Benchmark]
    public Task Get() => Send("/things/{id}", null, hasId: true);

    [Benchmark]
    public Task Flat() => Send("/flat/{id}", _flat, hasId: true);

    [Benchmark]
    public Task Wide() => Send("/wide", _wide);

    [Benchmark]
    public Task Nested() => Send("/nested", _nested);

    [Benchmark]
    public Task Whole() => Send("/whole", _whole);

    [GlobalCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    private static byte[] Json(object body) => JsonSerializer.SerializeToUtf8Bytes(body);

    private async Task Send(string route, byte[]? body, bool hasId = false)
    {
        await using var scope = _host.App.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Method = body is null ? "GET" : "POST";
        http.Request.Path = "/";
        http.Response.Body = Stream.Null;
        if (hasId)
        {
            http.Request.RouteValues["id"] = Id;
        }

        if (body is not null)
        {
            http.Request.ContentType = "application/json";
            http.Request.ContentLength = body.Length;
            http.Request.Body = new MemoryStream(body);
        }

        await _endpoints[route].RequestDelegate!(http);
        if (http.Response.StatusCode != 200)
        {
            throw new InvalidOperationException($"{route} answered {http.Response.StatusCode}.");
        }
    }
}
