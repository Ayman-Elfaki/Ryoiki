using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki;

/// <summary>A module: one assembly, one database schema. Goes on a <c>static partial class</c>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ModuleAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>The HTTP verb of a feature.</summary>
public enum Verb
{
    Get,
    Post,
    Put,
    Patch,
    Delete,

    /// <summary>
    /// Reads like <see cref="Get"/>, but sends what it asks for in the body. For searches that are too long for an address, or contain what
    /// should not be in one. Defined by RFC 10008, so make sure that what is between the caller and the host knows it.
    /// </summary>
    Query,
}

/// <summary>How the items of a response are separated.</summary>
public enum StreamFormat
{
    /// <summary>All of them together, as one JSON array.</summary>
    None,

    /// <summary>One JSON value in each line.</summary>
    JsonLines,

    /// <summary>What an <c>EventSource</c> in a browser reads. An <c>SseItem&lt;T&gt;</c> also has a type and an ID.</summary>
    ServerSentEvents,
}

/// <summary>
/// One use case. Goes on a <c>static partial class</c> holding a <c>Command</c> or <c>Query</c>, an optional
/// <c>Response</c>, and a static <c>Handle</c> method.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class FeatureAttribute : Attribute
{
    /// <summary>A feature callable only from code.</summary>
    public FeatureAttribute()
    {
    }

    /// <summary>A feature exposed as an HTTP endpoint.</summary>
    public FeatureAttribute(Verb verb, [StringSyntax("Route")] string route) => (Verb, Route) = (verb, route);

    public Verb? Verb { get; }

    public string? Route { get; }

    /// <summary>
    /// How often, at most, the feature runs again, from loading on, when someone else changes in the meantime what its decision rests on.
    /// Its caller only gets the conflict if that happens every time. What <c>Handle</c> does outside the database is done again as well.
    /// </summary>
    public int RetryOnConflict { get; set; }

    /// <summary>
    /// A client that got no answer can send the same request again and gets the answer to the first one, instead of doing everything
    /// twice. It has to send an <c>Idempotency-Key</c> of its own choice with every request, and the same one when it repeats it. The response
    /// is saved together with the decision, so one that fails does not use up the key.
    /// </summary>
    public bool Idempotent { get; set; }

    /// <summary>How long the response of an <see cref="Idempotent"/> feature is kept, such as "7.00:00:00" for a week. A day if it is not set.</summary>
    public string? KeepFor { get; set; }

    /// <summary>
    /// With <c>?validateOnly=true</c> the endpoint only checks the request: it reads and validates it, asks the policies and loads what it is
    /// about, but does not call <c>Handle</c>. The answer is 204, or the error that the real request would get. Behaviors do not run.
    /// </summary>
    public bool ValidateOnly { get; set; }

    /// <summary>
    /// Reads the message from the fields of an HTML form instead of JSON. An empty field counts as none. A message that holds an
    /// <c>IFormFile</c> comes from a form anyway. ASP.NET Core protects it from forms of other sites, unless the feature says
    /// <c>[RequireAntiforgeryToken(required: false)]</c>.
    /// </summary>
    public bool Form { get; set; }

    /// <summary>
    /// Sends each item of an <see cref="IAsyncEnumerable{T}"/> as soon as it is there, instead of an array when all are. Up to the first item
    /// the feature can still fail like any other. After that the client only sees that the response ends too early.
    /// </summary>
    public StreamFormat Stream { get; set; }

    /// <summary>The class with the <see cref="FeatureGroupAttribute"/> that the endpoint belongs to.</summary>
    public Type? Group { get; set; }
}

/// <summary>
/// Keeps the response of a feature that only reads, in the memory of each host, until one of the aggregates changes or the time is over. The key is the
/// message and the language of the caller, so whoever asks for the same gets the same. That is why it cannot depend on the user in any other
/// way than through its policies, which are asked every time.
/// </summary>
/// <param name="duration">How long it is kept if nothing changes, such as "00:10:00" for ten minutes.</param>
/// <param name="aggregates">
/// Everything of its module that the response is made from. A commit of any of them, by a feature, an event handler or a job, empties the cache of
/// every host. Other hosts hear of it as they do of an event for a handler with <see cref="OnAttribute.EveryHost"/>, a moment later.
/// </param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CachedAttribute(string duration, params Type[] aggregates) : Attribute
{
    public string Duration { get; } = duration;

    public IReadOnlyList<Type> Aggregates { get; } = aggregates;
}

/// <summary>
/// What several endpoints have in common, such as those for staff. Goes on a <c>static class</c>, also in an assembly that several modules
/// share, and features name it as their <see cref="FeatureAttribute.Group"/>. Every <see cref="RequireAttribute{TPolicy}"/> next to it is asked
/// after those of the module, except by a feature that is <see cref="PublicAttribute"/>. Attributes of ASP.NET Core next to it are on every
/// endpoint in it.
/// </summary>
/// <param name="prefix">What comes before the route of each feature, such as <c>/portal</c>.</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class FeatureGroupAttribute([StringSyntax("Route")] string prefix = "") : Attribute
{
    public string Prefix { get; } = prefix;
}

/// <summary>
/// Loads an aggregate state by the ID found on the handler's message. A parameter that may be null is null if there is none.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class LoadAttribute : Attribute
{
    /// <summary>The message property that holds the ID, when more than one could.</summary>
    public string? Key { get; set; }

    /// <summary>
    /// The message property that holds the version the caller has seen, a <see cref="long"/> or <c>long?</c>. Another one is a
    /// conflict. If the property is null, nothing is checked, unless the parameter may be null as well: then the caller has
    /// seen none, and it is a conflict if there is one.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// The same, but the property is read from the <c>If-Match</c> header of the request, which holds the <see cref="ETagAttribute"/> of
    /// what the caller has seen. If it is another one by now, the answer is a 412.
    /// </summary>
    public string? IfMatch { get; set; }
}

/// <summary>
/// Loads by specification. If the declaring class has a static method returning <typeparamref name="TSpecification"/>
/// it is used; otherwise the specification's parameters are filled from message properties of the same name and type.
/// A parameter that may be null is null if nothing matches.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class LoadAttribute<TSpecification> : Attribute
{
    /// <summary>The most items to load. Required when the parameter is a list, meaningless otherwise.</summary>
    public int Max { get; set; }

    /// <inheritdoc cref="LoadAttribute.Version"/>
    public string? Version { get; set; }

    /// <inheritdoc cref="LoadAttribute.IfMatch"/>
    public string? IfMatch { get; set; }
}

/// <summary>Only callers allowed by <typeparamref name="TPolicy"/> may run the feature.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class RequireAttribute<TPolicy> : Attribute;

/// <summary>
/// Anyone may call this endpoint, also anonymously. Every endpoint has either this or a <see cref="RequireAttribute{TPolicy}"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PublicAttribute : Attribute;

/// <summary>
/// On a static class: a pure domain service. On an instance class: an application service, registered as itself and
/// as every interface it implements.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ServiceAttribute(ServiceLifetime lifetime = ServiceLifetime.Scoped) : Attribute
{
    public ServiceLifetime Lifetime { get; } = lifetime;
}

/// <summary>
/// Reacts to an event. On a static class, its <c>Handle</c> method runs when the event arrives. In a workflow, a static
/// method starts an instance and an instance method moves it on.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class OnAttribute : Attribute
{
    /// <summary>In a workflow state: run this long after entering the state, such as "00:30:00", or "3.00:00:00" for three days.</summary>
    public string? After { get; set; }

    /// <summary>
    /// In a workflow state: run this method at the time that a <see cref="DateTimeOffset"/> property of the state says. Null means
    /// never. When a decision changes the time, only the new one counts.
    /// </summary>
    public string? At { get; set; }

    /// <summary>In a workflow: the event property that identifies the instance, when more than one could.</summary>
    public string? Key { get; set; }

    /// <summary>
    /// In a workflow: what becomes of the event if there is no instance for it. It goes for the event, whatever state would handle it.
    /// Do not ignore an event that may come before the one that starts the workflow: it would be lost.
    /// </summary>
    public Otherwise IfMissing { get; set; }

    /// <summary>
    /// In a workflow: what becomes of the event if neither the current state nor any later one handles it. One that is only too early is
    /// tried again in any case.
    /// </summary>
    public Otherwise IfLate { get; set; }

    /// <summary>
    /// On a static class: the handler runs on every host and not only on one of them, for example to empty a cache in memory. A host that is
    /// down misses the event, because what it held in memory is gone as well.
    /// </summary>
    public bool EveryHost { get; set; }
}

/// <summary>What becomes of an event that a workflow cannot handle.</summary>
public enum Otherwise
{
    /// <summary>It fails: one without an instance is tried again until it is given up, and one that is too late is given up at once.</summary>
    Fail,

    /// <summary>Nothing happens. The inbox and the log say why.</summary>
    Ignore,
}

/// <summary>Background work. Recurring when <see cref="Cron"/> or <see cref="Every"/> is set, otherwise queued with its <c>Args</c>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class JobAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>A five-field cron expression, in UTC unless there is a <see cref="TimeZone"/>.</summary>
    public string? Cron { get; set; }

    /// <summary>
    /// The time zone of <see cref="Cron"/>, such as "Europe/Berlin". What falls into the hour that the clocks skip runs right after it,
    /// and a fixed time in the hour that comes twice runs once.
    /// </summary>
    public string? TimeZone { get; set; }

    /// <summary>A fixed interval, such as "00:05:00", or "1.00:00:00" for a day.</summary>
    public string? Every { get; set; }

    /// <summary>
    /// The jobs of a module run one after another, except that each queue runs beside the others. Name one for work that takes long,
    /// so that nothing else waits for it.
    /// </summary>
    public string? Queue { get; set; }

    /// <summary>
    /// The property of <c>Args</c> that says what the job is about, such as the ID of an order. Jobs with the same key never run at the
    /// same time, and of those that are due the one that was queued first runs first. It also generates <c>Cancel</c> and <c>Reschedule</c>,
    /// which find the waiting jobs by it.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// Of the jobs with the same <see cref="Key"/> only the one that was queued last runs. The others are skipped, also those that would
    /// have been tried again. What already runs goes on.
    /// </summary>
    public bool Unique { get; set; }

    /// <summary>
    /// After a job has succeeded, skips others with the same <see cref="Key"/> for this long, such as "01:00:00". One that fails does not
    /// count.
    /// </summary>
    public string? UniqueFor { get; set; }

    /// <summary>
    /// How long after its time the job may still start, such as "00:10:00". After that it is skipped, or given up if it has failed before.
    /// </summary>
    public string? ExpiresAfter { get; set; }

    /// <summary>
    /// How long the job may run, such as "00:05:00", if that is not as long as its queue allows. Then its token is cancelled and it is tried
    /// again.
    /// </summary>
    public string? Timeout { get; set; }

    /// <summary>
    /// How many of these jobs may run at once, with <c>Handle(IReadOnlyList&lt;Args&gt; batch)</c> and in one commit. Whatever is due is
    /// taken, so a batch can also be smaller. If it fails, each of its jobs runs alone.
    /// </summary>
    public int Batch { get; set; }
}

/// <summary>
/// Says what to do when an event handler, a job or a workflow throws <typeparamref name="TException"/> or something derived from it.
/// The rule for the most specific exception counts. Without one it is tried again.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class OnErrorAttribute<TException>(Reaction reaction) : Attribute where TException : Exception
{
    public Reaction Reaction { get; } = reaction;

    /// <summary>How long the queue waits, such as "00:05:00". Only for <see cref="Reaction.Pause"/>, which needs it.</summary>
    public string? For { get; set; }
}

/// <summary>The same for an error that it returns.</summary>
/// <param name="code">The <see cref="Error.Code"/>.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class OnErrorAttribute(string code, Reaction reaction) : Attribute
{
    public string Code { get; } = code;

    public Reaction Reaction { get; } = reaction;

    /// <inheritdoc cref="OnErrorAttribute{TException}.For"/>
    public string? For { get; set; }
}

/// <summary>
/// Sends a property of a response as its <c>ETag</c>, usually the <c>Version</c> of an aggregate. A client that asks again with
/// <c>If-None-Match</c> gets a 304 without a body if it is still the same. So it has to change whenever anything in the response does.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ETagAttribute : Attribute;

/// <summary>
/// Reads a property of a message from a header. A list takes several values, separated by commas or in headers of the same name. An
/// empty header counts as none.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class HeaderAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>Reads a property of a message from a cookie. An empty cookie counts as none.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class CookieAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>
/// Fills a <c>byte[]</c>, a <c>string</c> or a <c>Stream</c> with the body as it was sent, for example to check a signature. Everything else
/// in the message comes from the route, the query string, headers or cookies then.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class RawBodyAttribute : Attribute;

/// <summary>
/// Turns your own attribute into a pipeline step: everything carrying it is wrapped by <paramref name="behavior"/>, an open generic
/// implementing <see cref="IBehavior{TMessage,TOutcome}"/>. That says whether it is for features, for event handlers, jobs and
/// workflows, or for all of them. An attribute can name several. On a module it goes for everything in it that the behaviors are for.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class BehaviorAttribute(Type behavior) : Attribute
{
    public Type Behavior { get; } = behavior;
}

/// <summary>
/// Adds a property of a message, an event or the <c>Args</c> of a job to the trace of whatever handles it, as
/// <c>ryoiki.message.order_id</c>. Not for secrets or personal data: whoever sees the traces can read it.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class TracedAttribute : Attribute;

/// <summary>
/// Keeps a property of an event or of the <c>Args</c> of a job out of everything that stays in the database. It is stored apart from the
/// rest and removed as soon as the work is over, also if it was given up. Nor are the messages of its failures stored, because they could
/// contain it. Whoever tries dead work again has to supply it once more.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SecretAttribute : Attribute;

/// <summary>
/// Announces a static class with <c>ConfigureServices(IServiceCollection)</c> and/or
/// <c>MapEndpoints(IEndpointRouteBuilder)</c> to the host. Emitted for modules; other generators may emit it too.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ModuleContributionAttribute(Type contribution) : Attribute
{
    public Type Contribution { get; } = contribution;
}

/// <summary>Marks the host assembly, which gets <c>AddRyoiki()</c> and <c>MapRyoiki()</c>.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class RyoikiHostAttribute : Attribute;
