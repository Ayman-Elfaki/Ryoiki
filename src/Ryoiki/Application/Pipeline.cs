namespace Ryoiki;

/// <summary>
/// Wraps a feature, an event handler, a job, or everything that a workflow does. Attach it with your own attribute marked
/// <see cref="BehaviorAttribute"/>. What it is for depends on how it implements this:
/// <list type="bullet">
/// <item><c>B&lt;TMessage, TOutcome&gt; : IBehavior&lt;TMessage, TOutcome&gt;</c> is for all of them.</item>
/// <item><c>B&lt;TMessage, TResponse&gt; : IBehavior&lt;TMessage, Result&lt;TResponse&gt;&gt;</c> is only for features.</item>
/// <item><c>B&lt;TMessage&gt; : IBehavior&lt;TMessage, Delivery&gt;</c> is only for event handlers, jobs and workflows.</item>
/// </list>
/// </summary>
/// <typeparam name="TMessage">
/// The message of the feature, the event, or the <c>Args</c> of the job. For a batch the <c>IReadOnlyList</c> that it takes, for a
/// feature or job without any <see cref="Success"/>, and for a timeout of a workflow <see cref="TimeoutArgs"/>.
/// </typeparam>
/// <typeparam name="TOutcome">
/// A <see cref="Result{T}"/> of a feature, or a <see cref="Delivery"/>. Both are an <see cref="IOutcome"/>.
/// </typeparam>
public interface IBehavior<TMessage, TOutcome>
{
    /// <param name="next">
    /// Runs the rest, with the commit. If this throws or returns a <see cref="Delivery.Retry"/> afterwards, a job runs again although it is
    /// committed. An event is not handled again.
    /// </param>
    Task<TOutcome> Handle(TMessage message, Next<TOutcome> next, CancellationToken cancellationToken);
}

/// <summary>Runs the rest of the pipeline.</summary>
public delegate Task<TOutcome> Next<TOutcome>();

/// <summary>What every <c>TOutcome</c> of an <see cref="IBehavior{TMessage,TOutcome}"/> has in common.</summary>
public interface IOutcome
{
    /// <summary>Whether it is a value and no error, or a <see cref="Delivery.Done"/>.</summary>
    bool Succeeded { get; }
}

/// <summary>Decides from the caller alone.</summary>
public interface IPolicy
{
    ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken);
}

/// <summary>Decides from the caller and the message, before anything is loaded.</summary>
public interface IPolicy<in TMessage>
{
    ValueTask<bool> Allows(ICurrentUser user, TMessage message, CancellationToken cancellationToken);
}

/// <summary>Decides from the caller, the message and the loaded state.</summary>
public interface IPolicy<in TMessage, in TState>
{
    ValueTask<bool> Allows(ICurrentUser user, TMessage message, TState state, CancellationToken cancellationToken);
}

/// <summary>Allows any authenticated caller.</summary>
public sealed class SignedIn : IPolicy
{
    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(user.IsAuthenticated);
}

/// <summary>Who is asking.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>The caller's identity as a typed ID.</summary>
    /// <exception cref="AccessDeniedException">The caller is anonymous or has no such identity.</exception>
    TId Id<TId>() where TId : struct, IId<TId>;

    bool HasClaim(string type, string value);

    /// <summary>Every value of a claim, such as the roles of the caller. Empty if there is none, or the caller is anonymous.</summary>
    IReadOnlyList<string> Claims(string type);
}

/// <summary>The caller outside a request: background work, or a host without authentication.</summary>
public sealed class AnonymousUser : ICurrentUser
{
    public bool IsAuthenticated => false;

    public TId Id<TId>() where TId : struct, IId<TId> => throw new AccessDeniedException();

    public bool HasClaim(string type, string value) => false;

    public IReadOnlyList<string> Claims(string type) => [];
}

/// <summary>Raised when an identity is needed and there is none. Features turn it into <see cref="Error.Forbidden"/>.</summary>
public sealed class AccessDeniedException() : Exception("The caller has no usable identity.");
