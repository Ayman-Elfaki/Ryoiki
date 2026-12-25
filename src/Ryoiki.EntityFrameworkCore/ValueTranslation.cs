using System.Collections.Concurrent;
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

    private static readonly ConcurrentDictionary<Type, Type?> Primitives = new();

    private static readonly ConcurrentDictionary<Type, bool> Parts = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        new Visitor().Visit(queryExpression);

    /// <summary>What a value object or an ID is stored as, or null if the type is neither.</summary>
    public static Type? Primitive(Type type) => Primitives.GetOrAdd(type, static type => type.GetInterfaces().Where(contract => contract.IsGenericType)
        .Select(contract => contract.GetGenericTypeDefinition() switch
        {
            var definition when definition == typeof(IValue<,>) => contract.GetGenericArguments()[1],
            var definition when definition == typeof(IId<>) => typeof(Guid),
            _ => null,
        }).FirstOrDefault(primitive => primitive is not null));

    /// <summary>Whether what it has are columns: a row, or a record in one that has columns of its own.</summary>
    public static bool IsStored(Expression owner) => owner.Type.IsAssignableTo(typeof(IRow)) || (IsPart(owner) && owner is MemberExpression { Expression: { } row } && IsStored(row));

    private static bool IsPart(Expression owner) => Parts.GetOrAdd(owner.Type, static type => type.IsDefined(typeof(ColumnsAttribute), inherit: false));

    private sealed class Visitor : ExpressionVisitor
    {
        [return: NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node) => base.Visit(node);

        protected override Expression VisitMember(MemberExpression node) =>
            node.Expression is { } value && node.Member.Name == "Value" && Primitive(value.Type) is not null && IsColumn(value)
                ? Expression.Convert(Expression.Convert(Visit(value), typeof(object)), node.Type)
                : base.VisitMember(node);


        /// <summary>
        /// Anything else, such as a value inside of a JSON column, is an object by the time the query is done with it. The last
        /// projection can still read its property, but not cast it.
        /// </summary>
        private static bool IsColumn(Expression value) => value is MemberExpression { Expression: { } owner, Member: PropertyInfo property }
            && (IsStored(owner) || (property.Name == "Value" && Nullable.GetUnderlyingType(owner.Type) is not null && IsColumn(owner)));
    }
}
