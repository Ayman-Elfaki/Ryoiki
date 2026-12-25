using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Models;

// Everything here is compared by value and holds no Roslyn objects, so unchanged input regenerates nothing.

internal sealed record TypeDeclaration(
    string Namespace, EquatableArray<string> Parents, string Header, string Name, string FullName, bool IsPublic)
{
    public string HintName(string suffix) => $"{FullName.Replace("global::", "")}.{suffix}.g.cs";

    /// <summary>The name with its enclosing types, for wire names that people read.</summary>
    public string LocalName => Namespace.Length == 0
        ? FullName.Replace("global::", "")
        : FullName.Substring("global::".Length + Namespace.Length + 1);
}

internal sealed record IdModel(TypeDeclaration Type);

internal sealed record ValueModel(
    TypeDeclaration Type, string Primitive, bool IsText, bool IsNumber, bool IsComparable,
    int MinLength, int MaxLength, string? Pattern, string Min, string Max);

/// <param name="Key">The property that it is about, as it is written in C#.</param>
/// <param name="KeyType">The name of its type.</param>
internal sealed record EventModel(TypeDeclaration Type, string Name, int Version, string? Key, string KeyType);

internal sealed record EntityDeclaration(TypeDeclaration Type);

internal sealed record SpecificationModel(TypeDeclaration Type, string State);

internal enum PropertyKind
{
    Id,
    Value,
    Primitive,
    Enum,
    Entities,
    NonEmptyEntities,
    Columns,
    Json,
}

/// <param name="Type">Fully qualified, without a nullable marker.</param>
/// <param name="Primitive">The stored type of a value object.</param>
/// <param name="Members">What a record with columns of its own holds.</param>
internal sealed record PropertyModel(
    string Name, string Type, bool Nullable, bool IsStruct, PropertyKind Kind,
    string Primitive = "", int MaxLength = 0, EntityModel? Entity = null, EquatableArray<PropertyModel> Members = default)
{
    public bool IsCollection => Kind is PropertyKind.Entities or PropertyKind.NonEmptyEntities;

    /// <summary>What two states must agree on to share a column.</summary>
    public string Storage => IsCollection ? Entity!.Type : Type;
}

internal sealed record EntityModel(string Name, string Type, string IdType, EquatableArray<PropertyModel> Properties);

/// <param name="Later">The states that this one can still lead to. Only known for workflows.</param>
internal sealed record StateModel(string Name, string Type, EquatableArray<PropertyModel> Properties, EquatableArray<string> Later);

/// <param name="State">The state that handles it; null for a static method, which starts the workflow.</param>
/// <param name="At">The property of the state that holds the deadline.</param>
/// <param name="IgnoresMissing">What it says about an event without an instance. Null if it says nothing.</param>
/// <param name="IgnoresLate">The same for one that comes too late.</param>
internal sealed record WorkflowHandler(
    string Method, string? State, string? StateType, string? Event, string EventName, int EventVersion, string? Key, long AfterTicks,
    string? At = null, EquatableArray<TracedModel> Traced = default, bool? IgnoresMissing = null, bool? IgnoresLate = null)
{
    /// <summary>Whether time triggers it, not an event.</summary>
    public bool IsTimeout => Event is null;
}

internal sealed record AggregateModel(
    TypeDeclaration Type, string IdType, EquatableArray<StateModel> States, bool IsWorkflow, bool IsStamped,
    EquatableArray<WorkflowHandler> Handlers, EquatableArray<FailureRuleModel> OnError, EquatableArray<BehaviorModel> Behaviors,
    bool HasHistory, RetentionModel? Retention);

/// <param name="Ended">The names of the states that nothing leads out of.</param>
internal sealed record RetentionModel(long KeepTicks, EquatableArray<string> Ended);

/// <summary>A property of a message that shows up in traces.</summary>
/// <param name="Property">As it is written in C#.</param>
/// <param name="Tag">Its name in the trace.</param>
internal sealed record TracedModel(string Property, string Tag);

/// <summary>What to do about an exception or, if that is null, about the errors with one code.</summary>
/// <param name="Reaction">The name of the enum member.</param>
internal sealed record FailureRuleModel(string? Exception, string? Code, string Reaction, long PauseTicks);

/// <summary>What a behavior can be around.</summary>
internal enum BehaviorKind
{
    /// <summary>Everything. It sees the whole outcome.</summary>
    Any,

    /// <summary>Only features. It is made for their response.</summary>
    Feature,

    /// <summary>Only event handlers, jobs and workflows, which all have the same outcome.</summary>
    Work,
}

/// <param name="Type">The name of the open generic, without its type parameters.</param>
internal sealed record BehaviorModel(string Type, BehaviorKind Kind);

internal enum ArgumentKind
{
    Message,
    Token,
    Service,
    JobScheduler,
    UnitOfWork,
    Loaded,
}

internal sealed record ArgumentModel(string Name, string Type, ArgumentKind Kind, LoadModel? Load = null);

/// <param name="IsOptional">Whether <c>Handle</c> also runs if there is none.</param>
/// <param name="Expression">The ID or the specification to load by, built from <c>message</c>; null when a method builds it.</param>
/// <param name="Version">The version that the caller has seen, built from <c>message</c>; null when it does not say.</param>
/// <param name="IsPrecondition">Whether that comes from an <c>If-Match</c> header.</param>
internal sealed record LoadModel(
    string Aggregate, string IdType, string State, bool IsList, bool IsOptional, int Max, bool ById,
    string? Expression, string? Builder, EquatableArray<ArgumentModel> BuilderArguments, string? Version, bool IsPrecondition = false);

internal enum Outcome
{
    Nothing,
    Result,
    ResultOfValue,
    Value,
    Decision,
    Decisions,
}

/// <summary>One aggregate that a handler decides about.</summary>
/// <param name="IsMany">Whether there are any number of them, which commit together.</param>
/// <param name="IsRemoved">Whether it is deleted.</param>
internal sealed record DecidedModel(string State, string Aggregate, string IdType, bool IsMany, bool IsRemoved);

internal enum HandlerKind
{
    Feature,
    Event,
    Job,
}

/// <param name="Decided">One for a decision or a list of them, several for a tuple, which commits as a whole.</param>
/// <param name="GaveUp">What its <c>GaveUp</c> takes, as arguments made of <c>message</c> and <c>failure</c>. Null if it has none.</param>
internal sealed record HandlerModel(
    TypeDeclaration Type, HandlerKind Kind, string? Message, EquatableArray<ArgumentModel> Arguments,
    Outcome Outcome, bool IsAsync, EquatableArray<DecidedModel> Decided,
    FeatureModel? Feature = null, string EventName = "", int EventVersion = 0,
    JobModel? Job = null,
    EquatableArray<FailureRuleModel> OnError = default, string? GaveUp = null,
    EquatableArray<TracedModel> Traced = default, EquatableArray<BehaviorModel> Behaviors = default, bool EveryHost = false);

/// <summary>What only a job has. A duration of 0 is one that it does not set.</summary>
/// <param name="ArgsArePublic">Whether other assemblies can see its arguments, and so queue it.</param>
/// <param name="Batch">How many run at once, or 0 if each runs alone.</param>
internal sealed record JobModel(
    string Name, string? Cron, long EveryTicks, string? TimeZone, string? Queue, bool ArgsArePublic, JobKeyModel? Key,
    long ExpiresAfterTicks, long TimeoutTicks, int Batch);

/// <summary>What a job is about.</summary>
/// <param name="Property">The property of its arguments, as it is written in C#.</param>
/// <param name="UniqueForTicks">How long no other job with the same key runs after it. 0 if that does not matter.</param>
internal sealed record JobKeyModel(string Property, string Type, bool IsUnique, long UniqueForTicks);

/// <param name="IsPublic">Whether other assemblies can see it.</param>
/// <param name="AllowsAnyone">Whether it is marked with <c>[Public]</c>.</param>
/// <param name="Validate">How to call its <c>Validate</c>. Null if it has none.</param>
/// <param name="Retries">How often it starts over after a conflict.</param>
/// <param name="KeepTicks">How long it remembers the responses to requests with an idempotency key. 0 if there is none.</param>
/// <param name="ETag">The property of the response that is its <c>ETag</c>, as it is written in C#.</param>
/// <param name="CanCheck">Whether a request can ask only to be checked.</param>
/// <param name="Body">What the body is if it is not JSON, as a <c>BodyKind</c>.</param>
/// <param name="Stream">How to create the format in which the items of the response are sent one by one.</param>
/// <param name="Group">What it has in common with other endpoints.</param>
/// <param name="Cached">How long its responses are kept in memory, and until what changes. Null if they are not.</param>
internal sealed record FeatureModel(
    string? Verb, string? Route, bool Reads, string Response, bool HasRespond, ValidateModel? Validate, bool IsPublic,
    bool AllowsAnyone, EquatableArray<PolicyModel> Policies, EquatableArray<WireModel> Wire, int Retries,
    long KeepTicks = 0, string? ETag = null, bool CanCheck = false, string? Body = null, string? Stream = null,
    GroupModel? Group = null, CachedModel? Cached = null);

/// <param name="Aggregates">What the response depends on.</param>
internal sealed record CachedModel(long Ticks, EquatableArray<string> Aggregates);

/// <param name="Prefix">Without a slash at the end. Empty if there is none.</param>
internal sealed record GroupModel(string Type, string Prefix, EquatableArray<PolicyModel> Policies);

/// <param name="IsLate">Whether it asks something else than the message, so that only those who are allowed may learn the answer.</param>
/// <param name="IsStream">Whether it returns an <c>IAsyncEnumerable</c>.</param>
internal sealed record ValidateModel(EquatableArray<ArgumentModel> Arguments, bool IsLate, bool IsAsync, bool IsStream);

internal enum PolicyScope
{
    User,
    Message,
    State,
}

/// <param name="Contract">The interface to ask through, because one policy can implement several.</param>
internal sealed record PolicyModel(string Type, string Contract, PolicyScope Scope, string? State, string? Argument);

internal enum WireKind
{
    Id,
    Value,
    Scalar,
    List,
    Collection,
    NonEmpty,
    Object,
    Json,
    File,
    Files,
    Change,
    Bytes,
    Text,
    Stream,
}

/// <summary>Where a request has a property of the message.</summary>
internal enum WireSource
{
    /// <summary>In the route, the body or the query string.</summary>
    Any,
    IfMatch,
    Header,
    Cookie,
    RawBody,
}

/// <summary>How to read one request property.</summary>
/// <param name="Default">What it is when the request leaves it out, as C#; null when that is null or an error.</param>
/// <param name="Key">The name of the header or cookie, if it comes from one.</param>
/// <param name="AllowsAny">Whether <c>If-Match: *</c> can be expressed, which asks for any version of something that exists.</param>
/// <param name="Problem">Why the serializer, which reads this as a whole, could not. The end of a sentence that starts with the name.</param>
internal sealed record WireModel(
    string Name, string Type, bool Nullable, bool IsStruct, WireKind Kind, string Primitive, EquatableArray<WireModel> Children,
    string? Default = null, string? Problem = null, WireSource Source = WireSource.Any, bool AllowsAny = false,
    string? Key = null);

internal sealed record ServiceModel(string Type, string Lifetime, EquatableArray<string> Interfaces);

/// <param name="Behaviors">Each is around everything in the module that it is for.</param>
/// <param name="Policies">What every endpoint of the module asks, unless it is public.</param>
internal sealed record ModuleModel(
    TypeDeclaration Type, string Name, EquatableArray<BehaviorModel> Behaviors, EquatableArray<PolicyModel> Policies);

/// <summary>What the rest of the assembly offers to a single generated file.</summary>
/// <param name="Type">The module class; null if there is none.</param>
internal sealed record ModuleContext(
    string Name, string? Type, TypeDeclaration? Database, bool HasEntityFramework, bool HasAspNetCore,
    EquatableArray<BehaviorModel> Behaviors, EquatableArray<PolicyModel> Policies);

internal sealed record ContributionModel(string Type, bool ConfiguresServices, bool MapsEndpoints);

internal sealed record HostModel(bool HasAspNetCore, EquatableArray<ContributionModel> Contributions);
