using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ryoiki.Generators.Tests;

public sealed class GeneratorTests
{
    /// <summary>Set UPDATE_SNAPSHOTS=1 to accept the current output, then review the difference.</summary>
    [Fact]
    public async Task Output_matches_the_snapshots_and_compiles()
    {
        var compilation = Compiler.Compile(Sources.Everything);
        Assert.Empty(await Compiler.Errors(compilation));

        var actual = Compiler.Driver().RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().Results.Single().GeneratedSources
            .ToDictionary(source => source.HintName + ".txt", source => source.SourceText.ToString().ReplaceLineEndings("\n"));
        var folder = Path.Combine(Compiler.Repository, "tests", "Ryoiki.Generators.Tests", "Snapshots");
        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(folder);
            foreach (var stale in Directory.GetFiles(folder, "*.g.cs.txt").Where(path => !actual.ContainsKey(Path.GetFileName(path))))
            {
                File.Delete(stale);
            }

            foreach (var (name, text) in actual)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, name), text, TestContext.Current.CancellationToken);
            }
        }

        Assert.Equal(Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, text) in actual)
        {
            Assert.Equal((await File.ReadAllTextAsync(Path.Combine(folder, name), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"), text);
        }
    }

    [Fact]
    public void An_unrelated_edit_regenerates_nothing()
    {
        var compilation = Compiler.Compile(Sources.Everything);
        var driver = Compiler.Driver().RunGenerators(compilation, TestContext.Current.CancellationToken);
        var edited = compilation.AddSyntaxTrees(Compiler.Parse("internal static class Unrelated { static int Answer() => 42; }", "Unrelated.cs"));

        var result = driver.RunGenerators(edited, TestContext.Current.CancellationToken).GetRunResult().Results.Single();

        var models = result.TrackedSteps[RyoikiGenerator.ModelStep].SelectMany(step => step.Outputs).ToList();
        Assert.NotEmpty(models);
        Assert.All(models, output => Assert.True(IsReused(output.Reason), output.Reason.ToString()));
        Assert.All(
            result.TrackedOutputSteps.SelectMany(steps => steps.Value).SelectMany(step => step.Outputs),
            output => Assert.True(IsReused(output.Reason), output.Reason.ToString()));
    }

    [Fact]
    public async Task A_row_is_configured_by_every_class_that_is_about_it()
    {
        var compilation = Compiler.Compile(Sources.Everything + """

            internal abstract class Named<TRow> : IEntityTypeConfiguration<TRow> where TRow : class, IAggregateRow
            {
                public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TRow> row) => row.HasIndex(r => r.State);
            }

            internal class AnyRow<TRow> : Named<TRow> where TRow : class, IAggregateRow;

            internal sealed partial class VisitStates : Named<VisitRow>;

            internal sealed partial class VisitStates : IEntityTypeConfiguration<VisitRow>;

            internal static class Nested
            {
                public sealed class CartStates(int unused = 1) : AnyRow<CartRow>
                {
                    public int Unused => unused;
                }
            }

            // It may belong to another database.
            internal sealed class Stranger
            {
                public int Id { get; set; }
            }

            internal sealed class StrangerConfiguration(string table) : IEntityTypeConfiguration<Stranger>
            {
                public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Stranger> row) => row.ToTable(table);
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        var database = Compiler.Generate(compilation).SyntaxTrees.Single(tree => tree.FilePath.EndsWith("ShopDb.Database.g.cs", StringComparison.Ordinal)).ToString();
        Assert.Equal(
            ["global::Shop.CartItemsConfiguration", "global::Shop.Nested.CartStates", "global::Shop.VisitStates"],
            database.Split('\n').Where(line => line.Contains("ApplyConfiguration", StringComparison.Ordinal))
                .Select(line => line.Trim().Replace("builder.ApplyConfiguration(new ", "", StringComparison.Ordinal).Replace("());", "", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_policy_covers_every_aggregate_it_is_about()
    {
        var compilation = Compiler.Compile(Sources.Everything + """

            public sealed class MaySwap : IPolicy, IPolicy<Swap.Command, Cart.Open>
            {
                public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true);
                public ValueTask<bool> Allows(ICurrentUser user, Swap.Command message, Cart.Open state, CancellationToken token) => new(true);
            }
            [Feature, Require<MaySwap>] public static partial class Swap
            {
                public sealed record Command(CartId Id, Name Name, int Least);
                static Decision<Cart.Open> Handle(Command command, [Load<Holding>] Cart.Open first, [Load<Limited>] Cart.Open second) =>
                    first.Add(second.Items[0]);
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        var handler = Generated(compilation, "Shop.Swap.Handler.g.cs");
        Assert.Contains("ICurrentUser>(services), cancellationToken))", handler);
        Assert.Contains("message, loaded_first!, cancellationToken))", handler);
        Assert.Contains("message, loaded_second!, cancellationToken))", handler);
    }

    [Fact]
    public async Task A_policy_for_any_message_is_asked_about_what_is_loaded()
    {
        var compilation = Compiler.Compile(Sources.Everything.Replace("Require<MayClose>", "Require<Owns>", StringComparison.Ordinal) + """

            public interface IAboutCart;
            public sealed class Owns : IPolicy<object, Cart.Open>, IPolicy<object, Cart.Done>, IPolicy<IAboutCart>
            {
                ValueTask<bool> IPolicy<object, Cart.Open>.Allows(ICurrentUser user, object message, Cart.Open state, CancellationToken token) => new(true);
                public ValueTask<bool> Allows(ICurrentUser user, object message, Cart.Done state, CancellationToken token) => new(true);
                public ValueTask<bool> Allows(ICurrentUser user, IAboutCart message, CancellationToken token) => new(true);
            }
            [Feature, Require<Owns>] public static partial class Swap
            {
                public sealed record Command(CartId Id, CartId From) : IAboutCart;
                static Decision<Cart.Open> Handle(Command command, [Load(Key = "Id")] Cart.Done first, [Load(Key = "From")] Cart.Open second) =>
                    second.Add(first.Items.First);
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        // The other state is not loaded here, and the message is not about a cart.
        var close = Generated(compilation, "Shop.CloseCart.Handler.g.cs");
        Assert.Contains("(global::Ryoiki.IPolicy<object, global::Shop.Cart.Open>)", close);
        Assert.DoesNotContain("(global::Ryoiki.IPolicy<object, global::Shop.Cart.Done>)", close);
        Assert.DoesNotContain("IAboutCart", close);

        var swap = Generated(compilation, "Shop.Swap.Handler.g.cs");
        Assert.Contains("message, loaded_first!, cancellationToken))", swap);
        Assert.Contains("message, loaded_second!, cancellationToken))", swap);
        Assert.Contains("(global::Ryoiki.IPolicy<global::Shop.IAboutCart>)", swap);
    }

    [Fact]
    public async Task A_policy_of_the_module_is_asked_by_every_endpoint_that_is_not_public()
    {
        const string asked = "GetRequiredService<global::Shop.Staff>(services)";
        var compilation = Compiler.Compile(Sources.Everything
            .Replace("[Module(\"shop\")]", "[Module(\"shop\"), Require<Staff>, Require<SignedIn>]", StringComparison.Ordinal)
            .Replace("[Feature(Verb.Post, \"/carts/{id}/items\"), Public]", "[Feature(Verb.Post, \"/carts/{id}/items\")]", StringComparison.Ordinal) + """

            public sealed class Staff : IPolicy
            {
                public ValueTask<bool> Allows(ICurrentUser user, CancellationToken token) => new(true);
            }
            [Feature] public static partial class Inside
            {
                static Result Handle() => Result.Ok;
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        Assert.Contains(asked, Generated(compilation, "Shop.AddItem.Handler.g.cs"));
        var close = Generated(compilation, "Shop.CloseCart.Handler.g.cs");
        Assert.Contains(asked, close);
        Assert.Contains("message, loaded_cart!, cancellationToken))", close);
        // It asks for the same policy itself, and once is enough.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(close, "SignedIn>\\(services\\)"));
        Assert.DoesNotContain(asked, Generated(compilation, "Shop.StartCart.Handler.g.cs"));
        Assert.DoesNotContain(asked, Generated(compilation, "Shop.Inside.Handler.g.cs"));
        Assert.Contains("TryAddScoped<global::Shop.Staff>()", Generated(compilation, "Shop.ShopModule.Module.g.cs"));
    }

    [Fact]
    public async Task A_decision_guards_everything_it_loaded()
    {
        var compilation = Compiler.Compile(Sources.Everything + """

            [Feature] public static partial class Fill
            {
                public sealed record Command(CartId Id, int Least);
                static Decision<Cart.Open> Handle(Command command, [Load] Cart.Open cart, [Load<Limited>(Max = 5)] IReadOnlyList<Cart.Open> others) =>
                    cart.Add(others[0].Items[0]);
            }
            [Feature] public static partial class Look
            {
                public sealed record Query(CartId Id);
                static int Handle(Query query, [Load] Cart.Open cart) => cart.Items.Count;
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        var handler = Generated(compilation, "Shop.Fill.Handler.g.cs");
        Assert.Contains(".Guard(loaded_cart!).TryGetValue(", handler);
        Assert.Contains("foreach (var item in loaded_others)", handler);
        Assert.Contains(".Guard(item).TryGetValue(", handler);

        // Neither reads nor batches, which commit one by one, have a commit that a guard could belong to.
        Assert.DoesNotContain("Guard", Generated(compilation, "Shop.Look.Handler.g.cs"));
        Assert.DoesNotContain("Guard", Generated(compilation, "Shop.CheckLimits.Handler.g.cs"));
    }

    [Fact]
    public async Task A_workflow_can_handle_two_events_of_the_same_simple_name()
    {
        var compilation = Compiler.Compile(Sources.Everything.Replace(
            "[On] public Decision<Packed> Pack(",
            "[On] public Decision<Over> Shut(Elsewhere.Closed closed) => new Over(Id);\n[On] public Decision<Packed> Pack(", StringComparison.Ordinal)
            + "\npublic static partial class Elsewhere { [Event(\"else.closed\")] public sealed partial record Closed(CartId CartId); }");
        Assert.Empty(await Compiler.Errors(compilation));
    }

    [Fact]
    public async Task Events_and_jobs_can_decide_about_several_aggregates_at_once()
    {
        var compilation = Compiler.Compile(Sources.Everything + """

            [On] public static partial class Follow
            {
                static async Task<(Decision<Cart.Open>, Decision<Shipping.Waiting>)> Handle(Closed closed)
                {
                    await Task.Yield();
                    return (Cart.Start(CartId.New()), Shipping.Begin(closed));
                }
            }
            [Job("pair", Every = "01:00:00")] public static partial class Pair
            {
                static (Decision<Cart.Open>, Decision<Cart.Open>) Handle() => (Cart.Start(CartId.New()), Cart.Start(CartId.New()));
            }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        // Only two of a kind can be the same one.
        Assert.DoesNotContain("state1!.Id == state2!.Id", Generated(compilation, "Shop.Follow.Handler.g.cs"));
        Assert.Contains("state1!.Id == state2!.Id", Generated(compilation, "Shop.Pair.Handler.g.cs"));
    }

    /// <summary>Such a module has no inbox, which usually puts the behaviors around a handler.</summary>
    [Fact]
    public async Task Behaviors_of_the_module_are_around_those_of_a_handler_also_without_a_database()
    {
        var compilation = Compiler.Compile("""
            [Behavior(typeof(Outer<>))] public sealed class OuterAttribute : Attribute;
            [Behavior(typeof(Inner<>))] public sealed class InnerAttribute : Attribute;
            public sealed class Outer<T> : IBehavior<T, Delivery>
            {
                public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next();
            }
            public sealed class Inner<T> : IBehavior<T, Delivery>
            {
                public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next();
            }
            [Module("mine"), Outer] public static partial class MyModule;
            [Event("mine.done")] public sealed partial record Done(int Number);
            [On, Inner] public static partial class Follow { static void Handle(Done done) { } }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        var code = Compiler.Generate(compilation).SyntaxTrees.Single(tree => tree.FilePath.EndsWith("Follow.Handler.g.cs", StringComparison.Ordinal)).ToString();
        var (inner, outer) = (code.IndexOf("global::Inner<global::Done>", StringComparison.Ordinal), code.IndexOf("global::Outer<global::Done>", StringComparison.Ordinal));
        Assert.True(inner > 0 && inner < outer, code);
        Assert.Contains("return Wrap(() => ", code, StringComparison.Ordinal);
    }

    /// <summary>On a module each is only around what it is for, which its interface says.</summary>
    [Fact]
    public async Task Behaviors_of_the_module_are_only_around_what_they_are_for()
    {
        var compilation = Compiler.Compile("""
            [Behavior(typeof(Any<,>)), Behavior(typeof(Asked<,>)), Behavior(typeof(Worked<>))] public sealed class AllAttribute : Attribute;
            public sealed class Any<T, TOutcome> : IBehavior<T, TOutcome> where TOutcome : IOutcome
            {
                public Task<TOutcome> Handle(T message, Next<TOutcome> next, CancellationToken token) => next();
            }
            public sealed class Asked<T, TResponse> : IBehavior<T, Result<TResponse>> where TResponse : notnull
            {
                public Task<Result<TResponse>> Handle(T message, Next<Result<TResponse>> next, CancellationToken token) => next();
            }
            public sealed class Worked<T> : IBehavior<T, Delivery>
            {
                public Task<Delivery> Handle(T message, Next<Delivery> next, CancellationToken token) => next();
            }
            [Module("mine"), All] public static partial class MyModule;
            [Event("mine.done")] public sealed partial record Done(int Number);
            [On] public static partial class Follow { static void Handle(Done done) { } }
            [Feature] public static partial class Ask { static int Handle() => 1; }
            """);
        Assert.Empty(await Compiler.Errors(compilation));

        var trees = Compiler.Generate(compilation).SyntaxTrees;
        var (follow, ask) = (Code("Follow"), Code("Ask"));
        Assert.Contains("global::Any<global::Done, global::Ryoiki.Delivery>", follow, StringComparison.Ordinal);
        Assert.Contains("global::Worked<global::Done>", follow, StringComparison.Ordinal);
        Assert.DoesNotContain("Asked", follow, StringComparison.Ordinal);
        Assert.Contains("global::Any<global::Ryoiki.Success, global::Ryoiki.Result<int>>", ask, StringComparison.Ordinal);
        Assert.Contains("global::Asked<global::Ryoiki.Success, int>", ask, StringComparison.Ordinal);
        Assert.DoesNotContain("Worked", ask, StringComparison.Ordinal);

        string Code(string type) => trees.Single(tree => tree.FilePath.EndsWith($"{type}.Handler.g.cs", StringComparison.Ordinal)).ToString();
    }

    [Fact]
    public async Task A_contracts_project_needs_no_module()
    {
        Assert.Empty(await Compiler.Errors("""
            namespace Contracts;
            [Id] public readonly partial record struct ThingId;
            [Value<string>] public sealed partial record Label;
            [Event("thing.made")] public sealed partial record ThingMade(ThingId ThingId, Label Label);
            """));
    }

    private static string Generated(CSharpCompilation compilation, string name) =>
        Compiler.Driver().RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().Results.Single().GeneratedSources
            .Single(source => source.HintName == name).SourceText.ToString();

    private static bool IsReused(IncrementalStepRunReason reason) =>
        reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged;
}
