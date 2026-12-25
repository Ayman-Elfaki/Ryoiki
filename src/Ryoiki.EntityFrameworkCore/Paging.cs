using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Ryoiki.EntityFrameworkCore;

public static class PagingExtensions
{
    /// <summary>
    /// Reads one page of a sorted query. It goes on after the values of the last item instead of counting rows, so that it is as
    /// fast on the last page as on the first, and nothing is repeated or left out because something was added in between.
    /// </summary>
    /// <remarks>
    /// The order is the one of the query. The ID is added to it, so that it is always the same. What is null comes last.
    /// </remarks>
    /// <param name="cursor">The <see cref="Page{T}.Next"/> or <see cref="Page{T}.Previous"/> of another page, or null for the first one.</param>
    /// <param name="size">How many items the caller wants. It gets at least one and at most <paramref name="maxSize"/>.</param>
    /// <param name="withTotal">Whether to count the whole list as well, which takes another query.</param>
    /// <returns>The page, or an <see cref="Error.Validation"/> if the cursor belongs to another list or order.</returns>
    public static Task<Result<Page<T>>> ToPage<TRow, T>(
        this IOrderedQueryable<TRow> rows,
        Cursor? cursor,
        int size,
        Expression<Func<TRow, T>> select,
        bool withTotal = false,
        int maxSize = 100,
        CancellationToken cancellationToken = default)
        where TRow : class, IRow => PageOf(rows, cursor, size, select, withTotal, maxSize, cancellationToken);

    /// <summary>The same for rows that are not generated.</summary>
    internal static async Task<Result<Page<T>>> PageOf<TRow, T>(
        IOrderedQueryable<TRow> rows,
        Cursor? cursor,
        int size,
        Expression<Func<TRow, T>> select,
        bool withTotal,
        int maxSize,
        CancellationToken cancellationToken)
        where TRow : class
    {
        var row = select.Parameters[0];
        var (source, keys) = SortKey.Of(rows, row);
        var list = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{typeof(TRow).FullName}: {string.Join(", ", keys)}")).AsSpan(0, 6));

        var isBackward = false;
        var page = source;
        if (cursor is not null)
        {
            if (cursor.In(list) is not { } place || SortKey.Read(keys, place.Keys) is not { } values)
            {
                return new Error.Validation("cursor", "Belongs to another list, or to another order of it. Start with the first page.");
            }

            isBackward = place.IsBackward;
            page = page.Where(Expression.Lambda<Func<TRow, bool>>(SortKey.Beyond(keys, values, isBackward), row));
        }

        size = Math.Clamp(size, 1, Math.Max(maxSize, 1));
        var found = await SortKey.Sort(page, keys, row, isBackward).Take(size + 1)
            .Select(Expression.Lambda<Func<TRow, Found<T>>>(
                Expression.MemberInit(
                    Expression.New(typeof(Found<T>)),
                    Expression.Bind(typeof(Found<T>).GetProperty(nameof(Found<>.Item))!, select.Body),
                    Expression.Bind(
                        typeof(Found<T>).GetProperty(nameof(Found<>.Keys))!,
                        Expression.NewArrayInit(typeof(object), keys.Select(key => Expression.Convert(key.Stored, typeof(object)))))),
                row))
            .ToListAsync(cancellationToken);

        var hasMore = found.Count > size;
        if (hasMore)
        {
            found.RemoveAt(size);
        }

        if (isBackward)
        {
            found.Reverse();
        }

        // Whoever goes back came from what is next, and the other way round.
        return new Page<T>(
            [.. found.Select(item => item.Item)],
            found is [.., var last] && (isBackward || hasMore) ? At(last, false) : null,
            found is [var first, ..] && (isBackward ? hasMore : cursor is not null) ? At(first, true) : null,
            withTotal ? await source.CountAsync(cancellationToken) : null);

        Cursor At(Found<T> item, bool before) => Cursor.At(list, [.. item.Keys.Select(SortKey.Write)], before);
    }

    private sealed class Found<T>
    {
        public required T Item { get; init; }

        public required object?[] Keys { get; init; }
    }
}

/// <summary>One of the things that a list is sorted by.</summary>
/// <param name="Sorted">What the query sorts by.</param>
/// <param name="Stored">The same as the database compares it, without the type that wraps it.</param>
internal sealed record SortKey(Expression Sorted, Expression Stored, bool IsDescending, bool CanBeNull)
{
    private static readonly JsonSerializerOptions Json = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>Whether a column can be null. That is written in attributes, which need not be read again for every page.</summary>
    private static readonly ConcurrentDictionary<PropertyInfo, bool> Nullables = new();

    private static readonly MethodInfo CompareText = typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    public override string ToString() => $"{Sorted}{(IsDescending ? " desc" : "")}";

    /// <summary>Takes the order off a query. The ID ends it, in the direction of what comes before.</summary>
    public static (IQueryable<TRow> Source, IReadOnlyList<SortKey> Keys) Of<TRow>(IOrderedQueryable<TRow> rows, ParameterExpression row)
        where TRow : class
    {
        var keys = new List<SortKey>();
        var expression = rows.Expression;
        for (var isFirst = false; !isFirst;)
        {
            if (expression is not MethodCallExpression { Method: { DeclaringType: { } type, Name: var name }, Arguments: [var source, UnaryExpression { Operand: LambdaExpression by }] }
                || type != typeof(Queryable) || !(name.StartsWith("OrderBy", StringComparison.Ordinal) || name.StartsWith("ThenBy", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("ToPage must directly follow OrderBy and ThenBy, without a comparer.");
            }

            keys.Insert(0, Create(new Replacement(by.Parameters[0], row).Visit(by.Body), name.EndsWith("Descending", StringComparison.Ordinal)));
            expression = source;
            isFirst = name.StartsWith("OrderBy", StringComparison.Ordinal);
        }

        // Nothing after the ID can make a difference.
        var id = keys.FindIndex(key => key.Sorted is MemberExpression { Member.Name: "Id" } member && member.Expression == row);
        if (id >= 0)
        {
            keys.RemoveRange(id + 1, keys.Count - id - 1);
        }
        else
        {
            keys.Add(Create(Expression.Property(row, "Id"), keys[^1].IsDescending));
        }

        return (rows.Provider.CreateQuery<TRow>(expression), keys);
    }

    private static SortKey Create(Expression sorted, bool isDescending)
    {
        var type = Nullable.GetUnderlyingType(sorted.Type) ?? sorted.Type;
        var canBeNull = IsNullable(sorted);
        if (canBeNull && type == sorted.Type && type.IsValueType)
        {
            // Such as a number in a record that is not there.
            sorted = Expression.Convert(sorted, typeof(Nullable<>).MakeGenericType(type));
        }

        var stored = type.IsEnum ? typeof(string) : type == typeof(bool) ? typeof(int) : ValueTranslation.Primitive(type) ?? type;
        var target = canBeNull && stored.IsValueType ? typeof(Nullable<>).MakeGenericType(stored) : stored;
        if (type == typeof(bool))
        {
            Expression number = Expression.Condition(
                Expression.Equal(sorted, Expression.Constant(true, sorted.Type)), Expression.Constant(1, target), Expression.Constant(0, target));
            return new(sorted, canBeNull ? Expression.Condition(IsNull(sorted), Expression.Constant(null, target), number) : number, isDescending, canBeNull);
        }

        var plain = stored == type ? sorted : Expression.Convert(Expression.Convert(sorted, typeof(object)), stored);
        return new(sorted, plain.Type == target ? plain : Expression.Convert(plain, target), isDescending, canBeNull);
    }

    /// <summary>A column is null if it may be, or if the record that it belongs to may be missing.</summary>
    private static bool IsNullable(Expression sorted) => sorted is MemberExpression { Expression: { } owner, Member: PropertyInfo property } && ValueTranslation.IsStored(owner)
        ? Nullables.GetOrAdd(property, static property => new NullabilityInfoContext().Create(property).ReadState != NullabilityState.NotNull)
            || (owner is MemberExpression && IsNullable(owner))
        : !sorted.Type.IsValueType || Nullable.GetUnderlyingType(sorted.Type) is not null;

    /// <summary>PostgreSQL puts null last when it sorts upwards and first when it sorts downwards. Only the second needs a word.</summary>
    public static IQueryable<TRow> Sort<TRow>(IQueryable<TRow> rows, IReadOnlyList<SortKey> keys, ParameterExpression row, bool isBackward)
    {
        var isFirst = true;
        foreach (var key in keys)
        {
            if (key is { IsDescending: true, CanBeNull: true })
            {
                By(IsNull(key.Sorted), isBackward);
            }

            By(key.Sorted, key.IsDescending != isBackward);
        }

        return rows;

        void By(Expression by, bool isDescending)
        {
            var method = (isFirst ? "OrderBy" : "ThenBy") + (isDescending ? "Descending" : "");
            rows = rows.Provider.CreateQuery<TRow>(Expression.Call(
                typeof(Queryable), method, [typeof(TRow), by.Type], rows.Expression, Expression.Quote(Expression.Lambda(by, row))));
            isFirst = false;
        }
    }

    /// <summary>
    /// What comes after a place, or before it. SQL compares null with nothing, so rows without a value would silently be missing if
    /// they were not asked for.
    /// </summary>
    public static Expression Beyond(IReadOnlyList<SortKey> keys, IReadOnlyList<object?> values, bool isBackward)
    {
        Expression? beyond = null;
        for (var i = keys.Count - 1; i >= 0; i--)
        {
            var strictly = keys[i].Beyond(values[i], isBackward);
            beyond = beyond is null ? strictly : Expression.OrElse(strictly, Expression.AndAlso(keys[i].Same(values[i]), beyond));
        }

        // Implied by the rest, but this is what an index can use.
        return keys is [{ CanBeNull: false } first, _, ..]
            ? Expression.AndAlso(Expression.OrElse(first.Beyond(values[0], isBackward), first.Same(values[0])), beyond!)
            : beyond!;
    }

    private Expression Beyond(object? value, bool isBackward)
    {
        if (value is null)
        {
            return isBackward ? Expression.Not(IsNull(Sorted)) : Expression.Constant(false);
        }

        var (left, right) = Stored.Type == typeof(string)
            ? (Expression.Call(CompareText, Stored, Parameter(value)), Expression.Constant(0))
            : (Stored, Parameter(value));
        var compared = IsDescending != isBackward ? Expression.LessThan(left, right) : Expression.GreaterThan(left, right);
        return CanBeNull && !isBackward ? Expression.OrElse(compared, IsNull(Sorted)) : compared;
    }

    private Expression Same(object? value) => value is null ? IsNull(Sorted) : Expression.Equal(Stored, Parameter(value));

    private static BinaryExpression IsNull(Expression value) => Expression.Equal(value, Expression.Constant(null, value.Type));

    /// <summary>Looks like a captured variable, so that EF Core sends a parameter and can use the same plan for every page.</summary>
    private Expression Parameter(object value)
    {
        var type = Nullable.GetUnderlyingType(Stored.Type) ?? Stored.Type;
        var captured = Expression.Field(Expression.Constant(Activator.CreateInstance(typeof(Captured<>).MakeGenericType(type), value)), "Value");
        return type == Stored.Type ? captured : Expression.Convert(captured, Stored.Type);
    }

    public static JsonElement Write(object? value) => JsonSerializer.SerializeToElement(value, value?.GetType() ?? typeof(object), Json);

    /// <summary>The values of a cursor, or null if they do not fit. Anyone can write one.</summary>
    public static IReadOnlyList<object?>? Read(IReadOnlyList<SortKey> keys, IReadOnlyList<JsonElement> values)
    {
        if (values.Count != keys.Count)
        {
            return null;
        }

        var read = new object?[keys.Count];
        for (var i = 0; i < read.Length; i++)
        {
            try
            {
                read[i] = values[i].Deserialize(keys[i].Stored.Type, Json);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                return null;
            }

            if ((read[i] is null && !keys[i].CanBeNull) || (read[i] is string text && text.Contains('\0')))
            {
                return null;
            }

            read[i] = read[i] is DateTimeOffset instant ? instant.ToUniversalTime() : read[i];
        }

        return read;
    }

    private sealed class Captured<T>(T value)
    {
        public readonly T Value = value;
    }

    private sealed class Replacement(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
