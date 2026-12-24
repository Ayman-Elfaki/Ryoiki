using System.ComponentModel;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace Ryoiki;

/// <summary>A rule about one state. The same expression runs in SQL and in memory.</summary>
public interface ISpecification<T> where T : class
{
    Expression<Func<T, bool>> ToExpression();

    bool IsSatisfiedBy(T candidate);

    static ISpecification<T> operator &(ISpecification<T> left, ISpecification<T> right) => Specification.And(left, right);

    static ISpecification<T> operator |(ISpecification<T> left, ISpecification<T> right) => Specification.Or(left, right);

    static ISpecification<T> operator !(ISpecification<T> inner) => Specification.Not(inner);
}

/// <summary>Support for generated specifications.</summary>
public static class Specification
{
    // Keyed by instance instead of cached in a field: a field would take part in record equality and survive `with`.
    private static readonly ConditionalWeakTable<object, Delegate> Compiled = [];

    public static ISpecification<T> And<T>(ISpecification<T> left, ISpecification<T> right) where T : class =>
        Combine(left, right, Expression.AndAlso);

    public static ISpecification<T> Or<T>(ISpecification<T> left, ISpecification<T> right) where T : class =>
        Combine(left, right, Expression.OrElse);

    public static ISpecification<T> Not<T>(ISpecification<T> inner) where T : class
    {
        var expression = inner.ToExpression();
        return new Composite<T>(Expression.Lambda<Func<T, bool>>(Expression.Not(expression.Body), expression.Parameters));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool Evaluate<T>(ISpecification<T> specification, T candidate) where T : class =>
        ((Func<T, bool>)Compiled.GetValue(specification, _ => Ordinal(specification.ToExpression()).Compile()))(candidate);

    /// <summary>Replaces calls to another specification's <c>IsSatisfiedBy</c> with that specification's own expression.</summary>
    public static Expression<Func<T, bool>> Inline<T>(Expression<Func<T, bool>> expression) =>
        (Expression<Func<T, bool>>)new Inliner().Visit(expression);

    /// <summary>
    /// Compares the beginning and end of text by its characters, as SQL does. .NET would go by the language of the server, which
    /// for example skips characters that cannot be seen.
    /// </summary>
    internal static Expression<Func<T, bool>> Ordinal<T>(Expression<Func<T, bool>> expression) =>
        (Expression<Func<T, bool>>)new OrdinalText().Visit(expression);

    private static Composite<T> Combine<T>(
        ISpecification<T> left, ISpecification<T> right, Func<Expression, Expression, Expression> combine) where T : class
    {
        var first = left.ToExpression();
        var second = right.ToExpression();
        var body = new Substitution(second.Parameters[0], first.Parameters[0]).Replace(second.Body);
        return new Composite<T>(Expression.Lambda<Func<T, bool>>(combine(first.Body, body), first.Parameters));
    }

    private sealed class Composite<T>(Expression<Func<T, bool>> expression) : ISpecification<T> where T : class
    {
        public Expression<Func<T, bool>> ToExpression() => expression;

        public bool IsSatisfiedBy(T candidate) => Evaluate(this, candidate);
    }

    private sealed class Substitution(Expression from, Expression to) : ExpressionVisitor
    {
        public Expression Replace(Expression node) => Visit(node)!;

        public override Expression? Visit(Expression? node) => node == from ? to : base.Visit(node);
    }

    private sealed class OrdinalText : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            node.Method.DeclaringType == typeof(string) && node.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith)
                && node is { Object: { } text, Arguments: [var part] } && part.Type == typeof(string)
                    ? Expression.Call(
                        Visit(text)!,
                        typeof(string).GetMethod(node.Method.Name, [typeof(string), typeof(StringComparison)])!,
                        Visit(part)!,
                        Expression.Constant(StringComparison.Ordinal))
                    : base.VisitMethodCall(node);
    }

    private sealed class Inliner : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node is not { Method.Name: "IsSatisfiedBy", Object: { } target, Arguments: [var candidate] }
                || target.Type.GetInterfaces().Append(target.Type).All(i =>
                    !i.IsGenericType || i.GetGenericTypeDefinition() != typeof(ISpecification<>)))
            {
                return base.VisitMethodCall(node);
            }

            var specification = Expression.Lambda(target).Compile().DynamicInvoke()
                ?? throw new InvalidOperationException("A nested specification was null.");
            var expression = (LambdaExpression)typeof(ISpecification<>).MakeGenericType(candidate.Type)
                .GetMethod(nameof(ISpecification<object>.ToExpression))!.Invoke(specification, null)!;
            return new Substitution(expression.Parameters[0], Visit(candidate)!).Replace(Visit(expression.Body)!);
        }
    }
}
