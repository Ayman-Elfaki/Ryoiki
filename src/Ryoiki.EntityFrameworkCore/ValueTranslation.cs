using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// Lets queries look into a column that holds a value object or an ID. EF Core stores <c>row.Name</c> as text, but does not know
/// what <c>row.Name.Value</c> is. It does know what a cast to the stored type is.
/// </summary>
internal sealed class ValueTranslation : IQueryExpressionInterceptor
{
    /// <summary>One for all, because EF Core keeps a set of its services per interceptor.</summary>
    public static readonly ValueTranslation Instance = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        new Visitor().Visit(queryExpression);

    private sealed class Visitor : ExpressionVisitor
    {
        [return: NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node) => base.Visit(node);

        protected override Expression VisitMember(MemberExpression node) =>
            node.Expression is { } value && node.Member.Name == "Value" && IsWrapper(value.Type) && IsColumn(value)
                ? Expression.Convert(Expression.Convert(Visit(value), typeof(object)), node.Type)
                : base.VisitMember(node);

        private static bool IsWrapper(Type type) => type.GetInterfaces().Any(contract =>
            contract.IsGenericType && contract.GetGenericTypeDefinition() is var definition
            && (definition == typeof(IValue<,>) || definition == typeof(IId<>)));

        /// <summary>
        /// Anything else, such as a value inside of a JSON column, is an object by the time the query is done with it. The last
        /// projection can still read its property, but not cast it.
        /// </summary>
        private static bool IsColumn(Expression value) => value is MemberExpression { Expression: { } owner, Member: PropertyInfo property }
            && (owner.Type.IsAssignableTo(typeof(IRow)) || (property.Name == "Value" && Nullable.GetUnderlyingType(owner.Type) is not null && IsColumn(owner)));
    }
}
