using Boards;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.Integration.Tests;

/// <summary>What a caller has seen, and what may not exist yet.</summary>
public sealed class ThemeTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Whoever_saves_must_have_seen_what_is_there()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = ThemeId.New();

        Assert.IsType<Error.Conflict>(await Save("red", 1));
        Assert.Null(await Save("red", null));
        Assert.IsType<Error.Conflict>(await Save("blue", null));
        Assert.IsType<Error.Conflict>(await Save("blue", 2));
        Assert.Null(await Save("blue", 1));
        Assert.IsType<Error.Conflict>(await Save("green", 1));
        Assert.Equal("blue 2", await app.Scalar<string>("SELECT color || ' ' || version FROM boards.themes"));

        Task<Error?> Save(string color, long? version) => app.In(async services =>
            Failure(await services.GetRequiredService<SaveTheme.Handler>().Handle(new(id, color, version), Token)));
    }

    [Fact]
    public async Task A_version_that_the_caller_leaves_out_is_not_checked()
    {
        await using var app = await BoardApp.Start(postgres);
        var (one, two) = (await Create(app, "red"), await Create(app, "blue"));

        Assert.IsType<Error.Conflict>(await Fix(one, 7));
        Assert.Null(await Fix(one, 1));
        Assert.Null(await Fix(two, null));

        Task<Error?> Fix(ThemeId id, long? version) => app.In(async services =>
            Failure(await services.GetRequiredService<FixTheme.Handler>().Handle(new(id, version), Token)));
    }

    [Fact]
    public async Task A_version_can_be_compared_with_what_a_specification_finds()
    {
        await using var app = await BoardApp.Start(postgres);
        await Create(app, "red");

        Assert.IsType<Error.NotFound>(await Fix("blue", 1));
        Assert.IsType<Error.Conflict>(await Fix("red", 2));
        Assert.Null(await Fix("red", 1));

        Task<Error?> Fix(string color, long version) => app.In(async services =>
            Failure(await services.GetRequiredService<FixColor.Handler>().Handle(new(color, version), Token)));
    }

    /// <summary>There is one, so creating another with the same ID would be wrong.</summary>
    [Fact]
    public async Task Another_state_is_not_the_same_as_none()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await Create(app, "red");
        Assert.Null(await app.In(async services =>
            Failure(await services.GetRequiredService<FixTheme.Handler>().Handle(new(id, null), Token))));

        Assert.IsType<Error.Conflict>(await Overwrite(app, id, "blue"));
        Assert.Equal("Fixed", await app.Scalar<string>("SELECT state FROM boards.themes"));
    }

    [Fact]
    public async Task Of_two_that_create_the_same_only_one_succeeds()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = ThemeId.New();
        Assert.IsType<Error.Conflict>(await Overwrite(app, id, "red", async () => Assert.Null(await Overwrite(app, id, "blue"))));
        Assert.Equal("blue 1", await app.Scalar<string>("SELECT color || ' ' || version FROM boards.themes"));
    }

    [Fact]
    public async Task What_was_found_is_guarded_until_the_commit()
    {
        await using var app = await BoardApp.Start(postgres);
        var id = await Create(app, "red");
        Assert.IsType<Error.Conflict>(await Overwrite(app, id, "green", async () => Assert.Null(await Overwrite(app, id, "blue"))));
        Assert.Equal("blue 2", await app.Scalar<string>("SELECT color || ' ' || version FROM boards.themes"));
    }

    [Fact]
    public async Task Nothing_matching_a_specification_is_null()
    {
        await using var app = await BoardApp.Start(postgres);
        Assert.Null(await Repaint("red", "blue"));
        Assert.Null(await Repaint("blue", "green"));
        Assert.Equal("green 2", await app.Scalar<string>("SELECT string_agg(color || ' ' || version, ',') FROM boards.themes"));

        await Create(app, "green");
        Assert.IsType<Error.Unexpected>(await Repaint("green", "red"));

        Task<Error?> Repaint(string color, string into) => app.In(async services =>
            Failure(await services.GetRequiredService<Repaint.Handler>().Handle(new(color, into), Token)));
    }

    private static async Task<ThemeId> Create(BoardApp app, string color)
    {
        var id = ThemeId.New();
        Assert.Null(await Overwrite(app, id, color));
        return id;
    }

    private static Task<Error?> Overwrite(BoardApp app, ThemeId id, string color, Func<Task>? meanwhile = null) => app.In(async services =>
    {
        services.GetRequiredService<Pause>().Reached = meanwhile ?? (() => Task.CompletedTask);
        return Failure(await services.GetRequiredService<OverwriteTheme.Handler>().Handle(new(id, color), Token));
    });

    private static Error? Failure<T>(Result<T> result) where T : notnull => result.TryGetValue(out Error? error) ? error : null;
}
