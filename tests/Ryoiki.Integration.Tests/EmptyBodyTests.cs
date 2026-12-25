using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Ryoiki.AspNetCore;

namespace Ryoiki.Integration.Tests;

/// <summary>Some clients name a type for a body that they do not send. PowerShell calls every POST a form, for example.</summary>
public sealed class EmptyBodyTests
{
    private const string Form = "application/x-www-form-urlencoded";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/route/7", Form, "", 200)]
    [InlineData("/route/7", "text/plain", "", 200)]
    [InlineData("/route/7", "nonsense", "", 200)]
    [InlineData("/route/7", null, "", 200)]
    [InlineData("/optional", Form, "", 200)]
    [InlineData("/required", Form, "", 400)]
    [InlineData("/special", Form, "", 415)]
    public async Task The_type_of_a_body_that_is_not_there_does_not_matter(string path, string? type, string body, int expected) =>
        Assert.Equal(expected, (await Send(path, type, body)).Status);

    [Theory]
    [InlineData("/route/7", Form, "id=7", 415)]
    [InlineData("/route/7", "text/plain", "{}", 415)]
    [InlineData("/optional", "text/plain", "{}", 415)]
    [InlineData("/optional", "nonsense", "{}", 415)]
    [InlineData("/optional", "application/merge-patch+json", "{}", 200)]
    [InlineData("/required", Form, "id=7", 415)]
    [InlineData("/required", "application/json", """{"id":"7"}""", 200)]
    [InlineData("/required", "Application/JSON; charset=utf-8", """{"id":"7"}""", 200)]
    [InlineData("/required", null, """{"id":"7"}""", 200)]
    [InlineData("/special", "application/vnd.special+json", """{"id":"7"}""", 200)]
    [InlineData("/special", "application/json", """{"id":"7"}""", 415)]
    public async Task That_of_one_that_is_there_still_does(string path, string? type, string body, int expected) =>
        Assert.Equal(expected, (await Send(path, type, body)).Status);

    /// <summary>A page of another site can send an empty form with the cookies of whoever looks at it.</summary>
    [Theory]
    [InlineData("Sec-Fetch-Site", "same-origin", 200)]
    [InlineData("Sec-Fetch-Site", "cross-site", 415)]
    [InlineData("Origin", "https://evil.example", 415)]
    public async Task An_empty_form_of_another_site_is_still_refused(string header, string value, int expected) =>
        Assert.Equal(expected, (await Send("/route/7", Form, "", header, value)).Status);

    private static async Task<Answer> Send(string path, string? type, string body, params string[] headers)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        FeatureEndpoints.AddServices(builder.Services);
        await using var app = builder.Build();
        Map(app, "/route/{id}", isRequired: true);
        Map(app, "/optional", isRequired: false);
        Map(app, "/required", isRequired: true);
        Map(app, "/special", isRequired: true, typeof(Special));
        await app.StartAsync(Token);

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        if (type is not null)
        {
            Assert.True(request.Content.Headers.TryAddWithoutValidation("Content-Type", type));
        }

        for (var i = 0; i < headers.Length; i += 2)
        {
            request.Headers.Add(headers[i], headers[i + 1]);
        }

        using var response = await app.GetTestClient().SendAsync(request, Token);
        return await Answer.Of(response);
    }

    private static void Map(WebApplication app, string route, bool isRequired, params Type[] declarations) =>
        FeatureEndpoints.Map<Command, string>(
            app, "POST", route, "test", route, isPublic: true, declarations,
            (RequestReader reader, out Command command) =>
            {
                command = new(isRequired ? reader.Required<string>("id", WireReaders.Scalar) : reader.Optional<string>("id", WireReaders.Scalar));
                return reader.IsValid;
            },
            (_, command, _) => Task.FromResult<Result<string>>(command.Id ?? "none"));

    private sealed record Command(string? Id);

    [Consumes("application/vnd.special+json")]
    private static class Special;
}
