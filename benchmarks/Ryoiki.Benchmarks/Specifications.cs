using System.Linq.Expressions;
using BenchmarkDotNet.Attributes;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Benchmarks;

/// <summary>Rules in memory, and on their way to SQL.</summary>
public class Specifications
{
    private static readonly Label Label = Parse("Fruit");

    private static readonly Basket.Open Fruit = Start();

    private static readonly Basket.Open Small = With(20);
    private static readonly Basket.Open Big = With(200);

    private readonly Labelled _reused = new(Label);
    private readonly BusyWith _reusedNested = new(Label, 3);

    /// <summary>What a handler does that makes a rule from its message.</summary>
    [Benchmark]
    public bool Check_new() => new Labelled(Label).IsSatisfiedBy(Fruit);

    [Benchmark]
    public bool Check_new_nested() => new BusyWith(Label, 3).IsSatisfiedBy(Fruit);

    [Benchmark]
    public bool Check_reused() => _reused.IsSatisfiedBy(Fruit);

    [Benchmark]
    public bool Check_reused_nested() => _reusedNested.IsSatisfiedBy(Fruit);

    /// <summary>One new rule for a list.</summary>
    [Benchmark]
    [Arguments(100)]
    [Arguments(1000)]
    public int Check_new_often(int times) => Count(new Labelled(Label), Fruit, times);

    /// <summary>The same for a rule that looks at 20 or 200 children of each.</summary>
    [Benchmark]
    [Arguments(20, 1)]
    [Arguments(200, 1)]
    [Arguments(20, 400)]
    [Arguments(200, 400)]
    public int Check_children_often(int children, int times) => Count(new Lacking(Label), children == 20 ? Small : Big, times);

    [Benchmark]
    public LambdaExpression Translate() => SpecificationTranslator.Translate<BasketRow, Basket.Open>(new Labelled(Label));

    [Benchmark]
    public LambdaExpression Translate_nested() => SpecificationTranslator.Translate<BasketRow, Basket.Open>(new BusyWith(Label, 3));

    private static int Count(ISpecification<Basket.Open> rule, Basket.Open basket, int times)
    {
        var count = 0;
        for (var i = 0; i < times; i++)
        {
            count += rule.IsSatisfiedBy(basket) ? 1 : 0;
        }

        return count;
    }

    private static Basket.Open With(int children) =>
        Start([.. Enumerable.Range(0, children).Select(i => Item.Create(Parse($"item {i}"), Amount.Parse(1).TryGetValue(out Amount? one) ? one : throw new InvalidOperationException()))]);

    private static Basket.Open Start(params EntityList<Item> items)
    {
        var basket = Basket.Start(BasketId.New(), Label, items, []);
        for (var i = 0; i < 5; i++)
        {
            basket = basket.Then(open => open.Increase());
        }

        return ((Decision<Basket.Open>.Accepted)basket).State;
    }

    internal static Label Parse(string text) => Label.Parse(text).TryGetValue(out Label? label) ? label : throw new ArgumentException(text);
}
