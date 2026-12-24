namespace Ryoiki;

/// <summary>Wraps a feature. Attach it with your own attribute marked <see cref="BehaviorAttribute"/>.</summary>
public interface IBehavior<TMessage, TResponse> where TResponse : notnull
{
    Task<Result<TResponse>> Handle(TMessage message, Next<TResponse> next, CancellationToken cancellationToken);
}

/// <summary>Runs the rest of the pipeline.</summary>
public delegate Task<Result<TResponse>> Next<TResponse>() where TResponse : notnull;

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
