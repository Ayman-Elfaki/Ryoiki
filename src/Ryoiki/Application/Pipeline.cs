namespace Ryoiki;

/// <summary>Wraps a feature. For events and jobs there is <see cref="IWorkBehavior{TMessage}"/>. Attach it with your own attribute marked <see cref="BehaviorAttribute"/>.</summary>
public interface IBehavior<TMessage, TResponse> where TResponse : notnull
{
    Task<Result<TResponse>> Handle(TMessage message, Next<TResponse> next, CancellationToken cancellationToken);
}

/// <summary>Runs the rest of the pipeline.</summary>
public delegate Task<Result<TResponse>> Next<TResponse>() where TResponse : notnull;

/// <summary>
/// Wraps an event handler, a job, or everything that a workflow does. Attach it with your own attribute marked
/// <see cref="BehaviorAttribute"/>.
/// </summary>
/// <typeparam name="TMessage">
/// The event, or the <c>Args</c> of the job. For a batch the <c>IReadOnlyList</c> that it takes, for a job without arguments
/// <see cref="Success"/>, and for a timeout of a workflow <see cref="TimeoutArgs"/>.
/// </typeparam>
public interface IWorkBehavior<TMessage>
{
    /// <param name="next">
    /// Runs the rest, with the commit. If this throws or returns a <see cref="Delivery.Retry"/> afterwards, a job runs again although it is
    /// committed. An event is not handled again.
    /// </param>
    Task<Delivery> Handle(TMessage message, WorkInfo work, NextWork next, CancellationToken cancellationToken);
}

/// <summary>Runs the rest of an event handler or job.</summary>
public delegate Task<Delivery> NextWork();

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
