using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>How a host keeps the responses of features with a <see cref="CachedAttribute"/>.</summary>
public sealed class CacheOptions
{
    /// <summary>
    /// How many bytes they may take up together, as JSON. When it is full, those that nobody has asked for lately make room.
    /// </summary>
    public long MaxBytes { get; set; } = 64 * 1024 * 1024;
}

/// <summary>An aggregate that a <see cref="CachedAttribute"/> names. Created by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record CachedAggregate(Type Aggregate, Type Row)
{
    internal string Name => Aggregate.FullName!;

    /// <summary>
    /// A filter that everyone has in common, such as one for what is deleted, does no harm. One for a branch or a tenant would, because the
    /// next caller gets the same response.
    /// </summary>
    internal void Check(IReadOnlyModel model)
    {
        var seen = new HashSet<IReadOnlyEntityType>();
        Check(model.FindEntityType(Row));

        void Check(IReadOnlyEntityType? entity)
        {
            if (entity is null || !entity.ClrType.IsAssignableTo(typeof(IRow)) || !seen.Add(entity))
            {
                return;
            }

            if (entity.GetDeclaredQueryFilters().Any(filter => filter.Expression is { } expression && Outside.IsUsedIn(expression)))
            {
                throw new InvalidOperationException(
                    $"A [Cached] names {Aggregate.Name}, but the query filter of {entity.ClrType.Name} depends on more than the row. A cached response would "
                    + $"show what one caller may see to all others. Take {Aggregate.Name} out of the [Cached], and with it the attribute from features that read it.");
            }

            foreach (var navigation in entity.GetNavigations())
            {
                Check(navigation.TargetEntityType);
            }
        }
    }

    /// <summary>Finds what a filter gets from elsewhere than its row, such as a property of the database class.</summary>
    private sealed class Outside : ExpressionVisitor
    {
        private bool _isFound;

        public static bool IsUsedIn(LambdaExpression filter)
        {
            var visitor = new Outside();
            visitor.Visit(filter.Body);
            return visitor._isFound;
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            var type = Nullable.GetUnderlyingType(node.Type) ?? node.Type;
            _isFound |= node.Value is not null && !(type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid));
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            // Such as DateTimeOffset.UtcNow. EF.Functions is only a place for methods.
            _isFound |= node.Expression is null && node.Member.DeclaringType != typeof(EF);
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _isFound |= node.Object is null && node.Arguments.Count == 0;
            return base.VisitMethodCall(node);
        }

        /// <summary>For example the database itself.</summary>
        protected override Expression VisitExtension(Expression node)
        {
            _isFound = true;
            return node;
        }
    }
}

/// <summary>
/// The responses of features with a <see cref="CachedAttribute"/>, in the memory of this host. Used by generated code.
/// </summary>
/// <remarks>
/// Each aggregate has a number that grows whenever one of its kind changes. It is part of what a response is kept under, as it was before the
/// query. So a slow query that has read old data ends up where nobody looks any more. Not a shared cache, because the numbers of two hosts
/// have nothing to do with each other.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CachedResponses(WorkerOptions workers, CacheOptions options, TimeProvider clock) : IDisposable
{
    /// <summary>The event in the outbox that tells every host what a commit has changed. Not one for applications.</summary>
    internal const string Changed = "ryoiki.changed";

    /// <summary>What an entry costs besides its response. Only an estimate.</summary>
    private const int Overhead = 512;

    /// <summary>A request can bring NaN, which JSON has no way to write otherwise.</summary>
    private static readonly JsonSerializerOptions Json = new(StoredJson.Options) { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly MemoryCache _entries = new(new MemoryCacheOptions { SizeLimit = options.MaxBytes });
    private readonly ConcurrentDictionary<string, long> _changes = new();

    /// <summary>A host that does not listen would never hear of a change.</summary>
    private bool IsListening => workers.EveryHost ?? workers.Enabled;

    /// <param name="keepFor">How long a response is kept if nothing changes.</param>
    /// <param name="aggregates">What it depends on.</param>
    public async Task<Result<TResponse>> Get<TMessage, TResponse>(
        string feature, TMessage message, TimeSpan keepFor, Type[] aggregates, Func<Task<Result<TResponse>>> run) where TResponse : notnull
    {
        if (!IsListening)
        {
            return await run();
        }

        // Before the query, or a change during it would go unnoticed.
        var key = Key(feature, message, aggregates);
        if (_entries.TryGetValue(key, out Entry? entry) && entry!.Until > clock.GetUtcNow())
        {
            Activity.Current?.SetTag("ryoiki.cached", true);
            return JsonSerializer.Deserialize<TResponse>(entry.Response, Json)!;
        }

        var result = await run();
        if (result.TryGetValue(out TResponse? response) && key == Key(feature, message, aggregates))
        {
            var written = JsonSerializer.SerializeToUtf8Bytes(response, Json);
            _entries.Set(key, new Entry(written, clock.GetUtcNow() + keepFor), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = keepFor,
                Size = written.Length + Overhead,
            });
        }

        return result;
    }

    internal void Raise(IEnumerable<string> aggregates)
    {
        foreach (var aggregate in aggregates)
        {
            _changes.AddOrUpdate(aggregate, 1, static (_, changes) => changes + 1);
        }
    }

    public void Dispose() => _entries.Dispose();

    internal static string Write(IEnumerable<string> aggregates) => JsonSerializer.Serialize(aggregates.Order(StringComparer.Ordinal));

    /// <summary>
    /// Everything that the response can depend on. A query may well return texts in the language of the request. The hash keeps what a message
    /// holds out of the memory, and its length the same.
    /// </summary>
    private string Key<TMessage>(string feature, TMessage message, Type[] aggregates)
    {
        var about = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message, Json)));
        var changes = string.Join('.', aggregates.Select(aggregate => _changes.GetValueOrDefault(aggregate.FullName!)));
        return $"{feature}|{CultureInfo.CurrentCulture.Name}|{CultureInfo.CurrentUICulture.Name}|{changes}|{about}";
    }

    internal static Task<Delivery> Hear(IServiceProvider services, EventEnvelope envelope)
    {
        services.GetRequiredService<CachedResponses>().Raise(JsonSerializer.Deserialize<string[]>(envelope.Payload)!);
        return Task.FromResult<Delivery>(new Delivery.Done());
    }

    private sealed record Entry(byte[] Response, DateTimeOffset Until);
}
