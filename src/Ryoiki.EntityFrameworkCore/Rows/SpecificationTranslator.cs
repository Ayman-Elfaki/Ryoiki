using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Rewrites a rule about a domain state into the same rule about its row.</summary>
public static class SpecificationTranslator
{
    public static Expression<Func<TRow, bool>> Translate<TRow, TState>(ISpecification<TState> specification)
        where TRow : class, IAggregateRow
        where TState : class
    {
        var expression = Specification.Inline(specification.ToExpression());
        var row = Expression.Parameter(typeof(TRow), "row");
        var body = new RowVisitor(expression.Parameters[0], row).Visit(expression.Body);

        // A state is nested in, and derived from, its aggregate. A rule about the aggregate itself spans all states.
        if (typeof(TState).DeclaringType is { } aggregate && typeof(TState).BaseType == aggregate)
        {
            var state = Expression.Property(row, nameof(IAggregateRow.State));
            body = Expression.AndAlso(Expression.Equal(state, Expression.Constant(typeof(TState).Name)), body);
        }

        return Expression.Lambda<Func<TRow, bool>>(body, row);
    }

    private sealed class RowVisitor(ParameterExpression state, ParameterExpression row) : ExpressionVisitor
    {
        private readonly Dictionary<ParameterExpression, ParameterExpression> _parameters = new() { [state] = row };

        [return: NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node) => base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node) =>
            _parameters.GetValueOrDefault(node, node);

        protected override Expression VisitMember(MemberExpression node)
        {
            if (Visit(node.Expression) is not { } target || target.Type == node.Expression!.Type)
            {
                return base.VisitMember(node);
            }

            var column = target.Type.GetProperty(node.Member.Name) ?? throw Unsupported(node);
            var value = Expression.Property(target, column);
            return Nullable.GetUnderlyingType(value.Type) == node.Type ? Expression.Convert(value, node.Type) : value;
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            // Casts between a state and its aggregate mean nothing to a row.
            var operand = Visit(node.Operand);
            return node.NodeType is ExpressionType.Convert or ExpressionType.TypeAs
                && operand.Type != node.Operand.Type && typeof(IRow).IsAssignableFrom(operand.Type)
                    ? operand
                    : node.Update(operand);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Object is not null || node.Method.DeclaringType != typeof(Enumerable)
                || Visit(node.Arguments[0]) is not { } source || !IsRowList(source.Type, out var item))
            {
                return base.VisitMethodCall(node);
            }

            if (node.Method.GetGenericArguments().Length != 1)
            {
                throw Unsupported(node);
            }

            var arguments = node.Arguments.Skip(1).Select(argument => VisitItemLambda(argument, item)).Prepend(source);
            return Expression.Call(node.Method.GetGenericMethodDefinition().MakeGenericMethod(item), arguments);
        }

        private Expression VisitItemLambda(Expression argument, Type item)
        {
            if (argument is not LambdaExpression { Parameters: [var entity] } lambda)
            {
                return Visit(argument);
            }

            var parameter = Expression.Parameter(item, entity.Name);
            _parameters[entity] = parameter;
            return Expression.Lambda(Visit(lambda.Body), parameter);
        }

        private static bool IsRowList(Type type, [NotNullWhen(true)] out Type? item)
        {
            item = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
                ? type.GetGenericArguments()[0]
                : null;
            return item is not null && typeof(IRow).IsAssignableFrom(item);
        }

        private static NotSupportedException Unsupported(Expression node) =>
            new($"A specification cannot use '{node}' because it has no SQL equivalent.");
    }
}
