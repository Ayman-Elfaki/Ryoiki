using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ryoiki;

/// <summary>An event on its way to its handlers.</summary>
/// <param name="Attempt">
/// Counted from 1. A handler that gave the event up in an earlier attempt is not asked again. On the first one it is, because then someone
/// wants the event to be tried anew. So a transport that makes an envelope of its own has to pass this on.
/// </param>
/// <param name="IsLast">Whether nobody tries again after this attempt, so that a handler that fails gives the event up.</param>
public sealed record EventEnvelope(
    Guid Id, string Name, int Version, string Payload, DateTimeOffset At, int Attempt = 1, bool IsLast = false)
{
    /// <summary>What <see cref="IWorkContext"/> held when the event was raised. A transport that makes an envelope of its own has to pass this on.</summary>
    public string? Context { get; init; }

    /// <summary>
    /// Whether the event has a <see cref="SecretAttribute"/>. It is in <see cref="Payload"/>, so that must not be stored or logged, and the
    /// messages of failures are not either. A transport that makes an envelope of its own has to pass this on.
    /// </summary>
    public bool HasSecret { get; init; }

    public T Read<T>() where T : IEvent =>
        JsonSerializer.Deserialize<T>(Payload, StoredJson.Options) ?? throw new JsonException($"Event {Name} has no payload.");
}

/// <summary>How a delivery ended.</summary>
public closed record Delivery : IOutcome
{
    bool IOutcome.Succeeded => this is Done;

    /// <summary>What went wrong, if that is known.</summary>
    public Failure? Cause { get; init; }

    /// <summary>How long everything in the same queue has to wait. See <see cref="Reaction.Pause"/>.</summary>
    public TimeSpan? Pause { get; init; }

    /// <summary>Handled, or handled before.</summary>
    public sealed record Done : Delivery
    {
        /// <summary>Why it was not handled but does not matter. See <see cref="Reaction.Skip"/>. Null if it was handled.</summary>
        public string? Skipped { get; init; }

        /// <summary>
        /// Whether it was skipped because the handler or job asks for that, for example with <see cref="JobAttribute.Unique"/> or
        /// <see cref="OnAttribute.IfLate"/>, and nothing failed.
        /// </summary>
        public bool IsExpected { get; init; }
    }

    /// <summary>Could not be handled yet. Tried again later, until attempts run out.</summary>
    public sealed record Retry(string Reason) : Delivery;

    /// <summary>Can never be handled. Kept for inspection.</summary>
    public sealed record Dead(string Reason) : Delivery;

    /// <summary>A failed handler is retried; the error may be transient.</summary>
    public static Delivery From(Result result) => result.TryGetValue(out Error? error)
        ? new Retry($"{error.Code}: {error.Message}") { Cause = Failure.From(error) }
        : new Done();
}

/// <summary>One handler of one event. Registered by generated code.</summary>
/// <param name="Deliver">Runs the handler once. A transport calls <see cref="Handle"/>, which also follows the rules for failures.</param>
public sealed record EventSubscription(
    string EventName,
    int EventVersion,
    string Handler,
    Func<IServiceProvider, EventEnvelope, CancellationToken, Task<Delivery>> Deliver)
{
    /// <summary>The type that the handler reads the event as. Without it the data of dead events cannot be changed.</summary>
    public Type? EventType { get; init; }

    /// <summary>What <c>[OnError]</c> says on the handler.</summary>
    public IReadOnlyList<FailureRule> OnError { get; init; } = [];

    /// <summary>The event that tells others that the handler gave up.</summary>
    public Func<EventEnvelope, Failure, IEvent?>? GaveUp { get; init; }

    /// <summary>Where the handler remembers what it is done with. Null for a module without a database.</summary>
    public IInbox? Inbox { get; init; }

    /// <summary>
    /// Handles an event. If that fails, the rules for the failure say what becomes of it. Once the handler skips the event or
    /// gives it up, it is not called for it again.
    /// </summary>
    public async Task<Delivery> Handle(IServiceScopeFactory scopes, EventEnvelope envelope, CancellationToken cancellationToken)
    {
        Delivery delivery;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var host = scope.ServiceProvider.GetService<HostFailureRules>()?.Rules ?? [];
            try
            {
                Restore(scope.ServiceProvider, envelope);
                delivery = FailureRuntime.React(await Deliver(scope.ServiceProvider, envelope, cancellationToken), OnError, host);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Logger(scope.ServiceProvider)?.LogError(exception, "{Handler} failed on {Event} {Id}.", Handler, envelope.Name, envelope.Id);
                delivery = FailureRuntime.React(exception, OnError, host);
            }
        }

        if (envelope.HasSecret)
        {
            delivery = FailureRuntime.WithoutMessage(delivery);
        }

        if (delivery is Delivery.Retry last && envelope.IsLast)
        {
            delivery = new Delivery.Dead($"Gave up after {envelope.Attempt} attempts. {last.Reason}") { Cause = last.Cause, Pause = last.Pause };
        }

        return delivery is Delivery.Dead or Delivery.Done { Skipped: not null }
            ? await Conclude(scopes, envelope, delivery)
            : delivery;
    }

    /// <summary>Gives an event up without trying it again, unless the handler is already done with it.</summary>
    public Task<Delivery> GiveUp(IServiceScopeFactory scopes, EventEnvelope envelope, Delivery.Dead reason) => Conclude(scopes, envelope, reason);

    /// <summary>
    /// In a scope of its own, because the one of the handler may be left with half of its work. Not cancelled by a shutdown or the
    /// end of the lease, because the handler is done and would be asked again.
    /// </summary>
    private async Task<Delivery> Conclude(IServiceScopeFactory scopes, EventEnvelope envelope, Delivery outcome)
    {
        if (Inbox is null)
        {
            return outcome;
        }

        await using var scope = scopes.CreateAsyncScope();
        Restore(scope.ServiceProvider, envelope);
        return await Inbox.Conclude(scope.ServiceProvider, envelope, Handler, outcome, Raised, CancellationToken.None);

        IEvent? Raised()
        {
            if (GaveUp is null || outcome is not Delivery.Dead dead)
            {
                return null;
            }

            try
            {
                return GaveUp(envelope, dead.Cause ?? new Failure(Failure.Unknown, dead.Reason));
            }
            catch (Exception exception)
            {
                // It would fail the same way again, for example because the event cannot be read.
                Logger(scope.ServiceProvider)?.LogError(
                    exception, "{Handler} gave up {Event} {Id}, but could not raise an event about it.", Handler, envelope.Name, envelope.Id);
                return null;
            }
        }
    }

    private void Restore(IServiceProvider services, EventEnvelope envelope) =>
        WorkContext.Restore(services, new WorkInfo(Handler, envelope.Attempt), envelope.Id, envelope.Context);

    private static ILogger? Logger(IServiceProvider services) =>
        services.GetService<ILoggerFactory>()?.CreateLogger(typeof(EventSubscription));
}

/// <summary>
/// A handler with <see cref="OnAttribute.EveryHost"/>. It has no <see cref="EventSubscription.Inbox"/>, and is not registered as a
/// subscription, because a transport would call it on one host only.
/// </summary>
public sealed record HostSubscription(EventSubscription Handler);

/// <summary>What the handlers of a module remember about events, saved together with what they do.</summary>
public interface IInbox
{
    /// <summary>
    /// How a handler was done with an event, or null if it is not. On the first attempt an event that it gave up counts as new,
    /// because someone wants it to be tried again.
    /// </summary>
    Task<Delivery?> Find(IServiceProvider services, EventEnvelope envelope, string handler, CancellationToken cancellationToken);

    /// <summary>
    /// Remembers that a handler skipped an event or gave it up, together with the event that this raises. If it was already done
    /// with it, that stays, and is returned.
    /// </summary>
    Task<Delivery> Conclude(
        IServiceProvider services, EventEnvelope envelope, string handler, Delivery outcome, Func<IEvent?> raise, CancellationToken cancellationToken);
}

/// <summary>Carries committed events to their handlers. The default runs them in this process.</summary>
public interface IEventTransport
{
    Task<Delivery> Publish(EventEnvelope envelope, CancellationToken cancellationToken);

    /// <summary>
    /// Called instead of trying again when attempts have run out and <see cref="Publish"/> did not end them, for example because
    /// the process died. A transport that runs handlers itself, or passes them on to another one, lets each of them give up. If
    /// this fails it is called again later.
    /// </summary>
    Task<Delivery> GiveUp(EventEnvelope envelope, Delivery.Dead reason, CancellationToken cancellationToken) =>
        Task.FromResult<Delivery>(reason);
}

/// <summary>Background work known to a module. Registered by generated code.</summary>
/// <param name="Queue">See <see cref="JobAttribute.Queue"/>.</param>
public sealed record JobDefinition(
    string Module,
    string Name,
    string? Cron,
    TimeSpan? Every,
    Func<IServiceProvider, string?, CancellationToken, Task<Delivery>> Run,
    string? Queue = null)
{
    /// <summary>The type of its arguments. Null if it has none.</summary>
    public Type? ArgsType { get; init; }

    /// <summary>Whether it runs by itself, by <see cref="Cron"/> or <see cref="Every"/>.</summary>
    public bool IsRecurring => Cron is not null || Every is not null;

    /// <summary>The time zone of <see cref="Cron"/>. Null for UTC.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Finds the <see cref="JobAttribute.Key"/> in the arguments. Null if the job has none.</summary>
    public Func<object, string>? Key { get; init; }

    /// <summary>See <see cref="JobAttribute.Unique"/>.</summary>
    public bool Unique { get; init; }

    /// <summary>See <see cref="JobAttribute.ExpiresAfter"/>. For a recurring job, because the others are queued with the time.</summary>
    public TimeSpan? ExpiresAfter { get; init; }

    /// <summary>How long it may run. Null for as long as its queue allows.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>How to run several at once. Null if each runs alone.</summary>
    public JobBatch? Batch { get; init; }

    /// <summary>What <c>[OnError]</c> says on the job.</summary>
    public IReadOnlyList<FailureRule> OnError { get; init; } = [];

    /// <summary>The event that tells others that the job was given up.</summary>
    public Func<string?, Failure, IEvent?>? GaveUp { get; init; }
}

/// <summary>How to run several jobs with the same name at once, in one commit.</summary>
/// <param name="Size">At most how many. See <see cref="JobAttribute.Batch"/>.</param>
/// <param name="Run">Takes the arguments of all of them.</param>
public sealed record JobBatch(int Size, Func<IServiceProvider, IReadOnlyList<string?>, CancellationToken, Task<Delivery>> Run);

/// <summary>
/// Queues background work in the current unit of work, so it is scheduled only if the commit succeeds. The same goes for changing what
/// is already waiting. The generated methods of a job are easier to use.
/// </summary>
public interface IJobScheduler
{
    /// <param name="key">What the job is about. See <see cref="JobAttribute.Key"/>.</param>
    /// <param name="expires">When it is too late to start it.</param>
    void Enqueue(string job, object? args, DateTimeOffset due, string? key = null, DateTimeOffset? expires = null);

    /// <summary>Skips the jobs with this key that have not started, or that wait for another attempt. What already runs goes on.</summary>
    void Cancel(string job, string key);

    /// <summary>
    /// Moves the jobs that <see cref="Cancel"/> would skip to another time. They have all their attempts then. Does nothing if there are none.
    /// </summary>
    /// <inheritdoc cref="Enqueue" path="/param[@name='expires']"/>
    void Reschedule(string job, string key, DateTimeOffset due, DateTimeOffset? expires = null);
}

/// <summary>Writes down what a job or event is about. Used by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class JobKey
{
    private const int MaxLength = 200;

    /// <summary>The same text for the same value everywhere. A long one is replaced by its hash, so that it fits into its column.</summary>
    public static string Of(object value)
    {
        var key = value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : $"{value}";
        return Short(key);
    }

    /// <summary>The same for values of several types, which are only equal if their type is.</summary>
    public static string Typed(string type, object value) => Short($"{type}:{Of(value)}");

    private static string Short(string key) => key.Length <= MaxLength && !key.Contains('\0') ? key : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
