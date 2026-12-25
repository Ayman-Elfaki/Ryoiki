using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ryoiki.Generators.Benchmarks;

/// <summary>A module as large as a real one, and a host that uses it.</summary>
internal static class Samples
{
    /// <summary>Each has an aggregate, and what belongs to it, in a file of its own.</summary>
    private const int Aggregates = 40;

    public static readonly CSharpParseOptions Parsing = new(LanguageVersion.Latest);

    private static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard.dll" or "mscorlib.dll"
                || name.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || name is "Ryoiki.dll" or "Ryoiki.EntityFrameworkCore.dll" or "Ryoiki.AspNetCore.dll"))
            .Select(path => MetadataReference.CreateFromFile(path))];

    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Linq.Expressions;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.EntityFrameworkCore;
        global using Ryoiki;
        global using Ryoiki.EntityFrameworkCore;
        """;

    private const string Module = """
        namespace Large;

        [Module("large")] public static partial class LargeModule;
        public sealed partial class LargeDb(DbContextOptions<LargeDb> options) : ModuleDbContext(options);
        """;

    public static readonly CSharpCompilation Large = Create("Large", [Usings, Module, .. Enumerable.Range(1, Aggregates).Select(Aggregate), .. Enumerable.Range(1, 200).Select(Plain)]);

    /// <summary>The module with its generated code, compiled.</summary>
    public static CSharpCompilation Host()
    {
        CSharpGeneratorDriver.Create([new RyoikiGenerator().AsSourceGenerator()], parseOptions: Parsing)
            .RunGeneratorsAndUpdateCompilation(Large, out var generated, out _);
        using var image = new MemoryStream();
        var result = generated.Emit(image);
        if (!result.Success)
        {
            throw new InvalidOperationException(string.Join('\n', result.Diagnostics.Where(problem => problem.Severity == DiagnosticSeverity.Error).Take(10)));
        }

        return Create("Host", [Usings, "[assembly: RyoikiHost]", .. Enumerable.Range(1, 200).Select(Plain)]).AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
    }

    public static SyntaxTree Parse(string source, string path) => CSharpSyntaxTree.ParseText(source, Parsing, path);

    private static CSharpCompilation Create(string name, IEnumerable<string> sources) => CSharpCompilation.Create(
        name, sources.Select((source, i) => Parse(source, $"{i}.cs")), References,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    /// <summary>What an application has besides what Ryoiki knows: classes with a base, objects and calls.</summary>
    private static string Plain(int number) => $$"""
        namespace Large.Plain;

        internal abstract class Base{{number}} { public abstract int Sum(IReadOnlyList<int> numbers); }

        internal sealed class Service{{number}} : Base{{number}}
        {
            private readonly List<int> _seen = new List<int>();
            private int _total;

            public override int Sum(IReadOnlyList<int> numbers)
            {
                var copy = new List<int>(numbers);
                foreach (var one in copy.Where(one => one > 0).OrderBy(one => one))
                {
                    _total += one;
                    _seen.Add(one);
                }

                var text = new System.Text.StringBuilder();
                text.Append(_total).Append(' ').Append(_seen.Count);
                object boxed = _total;
                return text.ToString().Length + (int)boxed + Math.Max(copy.Count, _seen.Capacity);
            }
        }
        """;

    public static string Aggregate(int number) => $$"""
        namespace Large;

        [Id] public readonly partial record struct Thing{{number}}Id;
        [Id] public readonly partial record struct Part{{number}}Id;
        [Value<string>(MaxLength = 50)] public sealed partial record Name{{number}};
        [Event("large.finished{{number}}")] public sealed partial record Finished{{number}}(Thing{{number}}Id ThingId, DateTimeOffset At);

        [Entity] public sealed partial record Part{{number}}(Part{{number}}Id Id, Name{{number}} Name, int Amount)
        {
            public static Part{{number}} Create(Name{{number}} name, int amount) => new(Part{{number}}Id.New(), name, amount);
        }

        [Aggregate]
        public closed partial record Thing{{number}}(Thing{{number}}Id Id)
        {
            public static Decision<Open> Start(Thing{{number}}Id id, Name{{number}} name) => new Open(id, name, []);

            public sealed partial record Open(Thing{{number}}Id Id, Name{{number}} Name, EntityList<Part{{number}}> Parts) : Thing{{number}}(Id)
            {
                public Decision<Open> Add(Part{{number}} part) => this with { Parts = Parts.With(part) };

                public Decision<Done> Finish(DateTimeOffset at) => new Done(Id, Name, at).Raise(new Finished{{number}}(Id, at));
            }

            public sealed partial record Done(Thing{{number}}Id Id, Name{{number}} Name, DateTimeOffset At) : Thing{{number}}(Id);
        }

        [Specification]
        public sealed partial record Named{{number}}(Name{{number}} Name)
        {
            Expression<Func<Thing{{number}}.Open, bool>> Criteria() => thing => thing.Name == Name;
        }

        [Feature(Verb.Post, "/things{{number}}"), Public]
        public static partial class Start{{number}}
        {
            public sealed partial record Command(Name{{number}} Name);
            public sealed record Response(Thing{{number}}Id Id);
            static Decision<Thing{{number}}.Open> Handle(Command command) => Thing{{number}}.Start(Thing{{number}}Id.New(), command.Name);
            static Response Respond(Thing{{number}}.Open thing) => new(thing.Id);
        }

        [Feature(Verb.Post, "/things{{number}}/{id}/parts"), Public]
        public static partial class AddPart{{number}}
        {
            public sealed partial record Command(Thing{{number}}Id Id, Name{{number}} Name, int Amount);
            static Decision<Thing{{number}}.Open> Handle(Command command, [Load] Thing{{number}}.Open thing) => thing.Add(Part{{number}}.Create(command.Name, command.Amount));
        }

        [Feature(Verb.Post, "/things{{number}}/{id}/finish"), Public]
        public static partial class Finish{{number}}
        {
            public sealed partial record Command(Thing{{number}}Id Id);
            static Decision<Thing{{number}}.Done> Handle(Command command, [Load] Thing{{number}}.Open thing, TimeProvider clock) => thing.Finish(clock.GetUtcNow());
        }

        [Feature]
        public static partial class FinishByName{{number}}
        {
            public sealed record Command(Name{{number}} Name);
            static Named{{number}} Which(Command command) => new(command.Name);
            static Decision<Thing{{number}}.Done> Handle(Command command, [Load<Named{{number}}>] Thing{{number}}.Open thing, TimeProvider clock) => thing.Finish(clock.GetUtcNow());
        }

        [On]
        public static partial class OnFinished{{number}}
        {
            static void Handle(Finished{{number}} finished)
            {
            }
        }
        """;
}
