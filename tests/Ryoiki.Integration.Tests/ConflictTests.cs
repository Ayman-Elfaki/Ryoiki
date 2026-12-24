using Boards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Integration.Tests;

public sealed class ConflictTests(Postgres postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("one_label EXCLUDE (label WITH =)", "locker.label_taken", "Another locker has this label.")]
    [InlineData("one_label EXCLUDE (label WITH =) DEFERRABLE INITIALLY DEFERRED", "locker.label_taken", "Another locker has this label.")]
    [InlineData("unnamed EXCLUDE (label WITH =)", "conflict", "This is in the way of something that already exists.")]
    [InlineData("unnamed UNIQUE (label)", "conflict", "This already exists.")]
    [InlineData("no_ghosts CHECK (label <> 'b')", "locker.unknown_office", "There is no such office.")]
    public async Task A_constraint_becomes_a_conflict_with_its_own_code(string constraint, string code, string message)
    {
        await using var app = await BoardApp.Start(postgres);
        Assert.Null(await Rent(app, "a"));
        await app.Scalar<object>($"ALTER TABLE boards.lockers ADD CONSTRAINT {constraint}");

        var error = Assert.IsType<Error.Conflict>(await Rent(app, constraint.Contains("CHECK", StringComparison.Ordinal) ? "b" : "a"));
        Assert.Equal((code, message), (error.Code, error.Message));
        Assert.Equal(1L, await app.Scalar<long>("SELECT count(*) FROM boards.lockers"));
        Assert.Null(await Rent(app, "c"));
    }

    /// <summary>Nobody expected it, so it is a mistake in the application and not an answer for the caller.</summary>
    [Fact]
    public async Task A_constraint_that_nobody_named_is_an_error()
    {
        await using var app = await BoardApp.Start(postgres);
        await app.Scalar<object>("ALTER TABLE boards.lockers ADD CONSTRAINT odd CHECK (label <> 'b')");
        await Assert.ThrowsAsync<DbUpdateException>(() => Rent(app, "b"));
    }

    [Fact]
    public void An_index_that_refuses_nothing_cannot_have_a_conflict()
    {
        using var db = new Careless(new DbContextOptionsBuilder<Careless>().UseNpgsql("Host=nowhere").Options);
        Assert.Contains("is not unique", Assert.Throws<InvalidOperationException>(() => db.Model).Message, StringComparison.Ordinal);
    }

    private static Task<Error?> Rent(BoardApp app, string label) => app.In(async services =>
    {
        services.GetRequiredService<IAggregateStore<Locker, LockerId>>().Add(Locker.Rent(LockerId.New(), OfficeId.New(), label));
        var saved = await services.GetRequiredKeyedService<IUnitOfWork>("boards").Commit(Token);
        return saved.TryGetValue(out Error? error) ? error : null;
    });

    /// <summary>Abstract, so that nobody takes it for the database of a module.</summary>
    private abstract class Unowned(DbContextOptions options) : ModuleDbContext(options);

    private sealed class Careless(DbContextOptions<Careless> options) : Unowned(options)
    {
        protected override string Module => "careless";

        protected override void ConfigureRows(ModelBuilder builder) =>
            builder.Entity<Thing>().HasIndex(thing => thing.Name).HasConflict("taken", "Taken.");

        private sealed class Thing
        {
            public int Id { get; set; }

            public string Name { get; set; } = "";
        }
    }
}
