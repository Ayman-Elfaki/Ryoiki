using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ryoiki;

/// <summary>
/// What goes along with everything that this scope causes: it is stored with each event and job, and is there again when they run,
/// and in what they cause in turn. What you change applies to the events and jobs that come after it.
/// </summary>
public interface IWorkContext
{
    /// <summary>
    /// The same for everything that one request led to. It is the ID of the request's trace, unless you set another one, or that of the
    /// event or job if nothing else has caused it.
    /// </summary>
    string CorrelationId { get; set; }

    /// <summary>
    /// Who was signed in when all of this began. Null if nobody was. This tells what happened and allows nothing, because
    /// <see cref="ICurrentUser"/> stays anonymous in the background.
    /// </summary>
    TId? CausedBy<TId>() where TId : struct, IId<TId>;

    /// <summary>The event handler or job that this scope runs. Null in a request.</summary>
    WorkInfo? Work { get; }

    /// <summary>A short text of your own, such as the tenant. Null if there is none, and to remove it.</summary>
    string? this[string name] { get; set; }
}

/// <summary>The event handler or job that is running.</summary>
/// <param name="Name">The module and the name of the handler or job, such as <c>billing.OnOrderPlaced</c> or <c>orders.send-receipt</c>.</param>
/// <param name="Attempt">Counted from 1.</param>
public sealed record WorkInfo(string Name, int Attempt);

/// <summary>Keeps the context of one scope. Used by generated code and the queues.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class WorkContext(IServiceProvider services) : IWorkContext
{
    /// <summary>It is stored with every event and job.</summary>
    private const int MaxLength = 4000;

    private const int MaxCorrelationLength = 200;

    private readonly SortedDictionary<string, string> _values = new(StringComparer.Ordinal);
    private string? _correlationId;
    private Guid? _user;

    public WorkInfo? Work { get; private set; }

    public string CorrelationId
    {
        // Fixed when it is first needed, because everything has to agree on it.
        get => _correlationId ??= Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current.TraceId.ToString() : $"{Guid.NewGuid():N}";
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, MaxCorrelationLength);
            _correlationId = value;
        }
    }

    public string? this[string name]
    {
        get => _values.GetValueOrDefault(name);
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (value is null)
            {
                _values.Remove(name);
                return;
            }

            if (_values.Where(other => other.Key != name).Sum(other => other.Key.Length + other.Value.Length) + name.Length + value.Length > MaxLength)
            {
                throw new ArgumentException($"The context would hold more than {MaxLength} characters. Store what is large, and put its ID here.", nameof(value));
            }

            _values[name] = value;
        }
    }

    public TId? CausedBy<TId>() where TId : struct, IId<TId> => User() is { } id ? TId.From(id) : null;

    public static void AddTo(IServiceCollection services)
    {
        services.TryAddScoped<WorkContext>();
        services.TryAddScoped<IWorkContext>(static provider => provider.GetRequiredService<WorkContext>());
    }

    /// <summary>Continues what caused an event or a job. Called first in every scope that runs or ends one.</summary>
    /// <param name="id">Of the event or job. It stays the same when that is tried again.</param>
    /// <param name="stored">What <see cref="Store"/> returned. Of a batch only that is kept which goes for all of it.</param>
    public static void Restore(IServiceProvider services, WorkInfo work, Guid id, params IReadOnlyList<string?> stored)
    {
        if (services.GetService<WorkContext>() is not { } context)
        {
            return;
        }

        var all = stored.Select(Read).ToList();
        var first = all[0];
        context.Work = work;
        context._correlationId = Shared(one => one?.Id) ?? $"{id:N}";
        context._user = Shared(one => one?.User);
        context._values.Clear();
        foreach (var (name, value) in first?.Values ?? [])
        {
            if (Shared(one => one?.Values?.GetValueOrDefault(name)) is not null)
            {
                context._values[name] = value;
            }
        }

        T? Shared<T>(Func<Content?, T?> part) => all.TrueForAll(one => Equals(part(one), part(first))) ? part(first) : default;
    }

    /// <summary>What an event or job of this scope takes along.</summary>
    public string Store() => JsonSerializer.Serialize(new Content(CorrelationId, User(), _values.Count == 0 ? null : new(_values)), StoredJson.Options);

    /// <summary>What an event or job took along, or what it would have taken along if it was queued without any.</summary>
    public static string Continue(string? stored, Guid id) => stored ?? JsonSerializer.Serialize(new Content($"{id:N}", null, null), StoredJson.Options);

    private static Content? Read(string? stored) => stored is null ? null : JsonSerializer.Deserialize<Content>(stored, StoredJson.Options);

    /// <summary>Asked each time, because a request can start before anyone is signed in. In the background only what was stored counts.</summary>
    private Guid? User() => Work is not null || services.GetService<ICurrentUser>() is not { IsAuthenticated: true } user ? _user : IdOf(user);

    /// <summary>The ID of someone who is signed in, or null if their identity is not an ID, such as that of a machine.</summary>
    public static Guid? IdOf(ICurrentUser user)
    {
        try
        {
            return user.Id<Identity>().Value;
        }
        catch (AccessDeniedException)
        {
            return null;
        }
    }

    private sealed record Content(string Id, Guid? User, Dictionary<string, string>? Values);

    private readonly record struct Identity(Guid Value) : IId<Identity>
    {
        public static Identity From(Guid value) => new(value);
    }
}
