using System.ComponentModel;

namespace Ryoiki;

/// <summary>A response that also decides about the status and the <c>Location</c> header. Used by the endpoints.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IAnswer
{
    int Status { get; }

    string? Location { get; }

    /// <summary>What is sent. Null for nothing.</summary>
    object? Body { get; }
}

/// <summary>
/// Answers a request with 201 and says where the new thing is. Only <paramref name="Value"/> is the body.
/// </summary>
/// <param name="Location">
/// The route of a feature, such as <c>$"/orders/{order.Id}"</c>. It is completed with whatever the host puts in front of its routes.
/// </param>
public sealed record Created<T>(string Location, T Value) : IAnswer where T : notnull
{
    int IAnswer.Status => 201;

    object IAnswer.Body => Value;
}

/// <inheritdoc cref="Created{T}"/>
public sealed record Created(string Location) : IAnswer
{
    int IAnswer.Status => 201;

    object? IAnswer.Body => null;
}

/// <summary>
/// Answers a request with 202, because the work has only begun, and can say where to see how far it is. Only
/// <paramref name="Value"/> is the body.
/// </summary>
/// <param name="Location">The route of a feature, as for <see cref="Created{T}"/>.</param>
public sealed record Accepted<T>(string? Location, T Value) : IAnswer where T : notnull
{
    int IAnswer.Status => 202;

    object IAnswer.Body => Value;
}

/// <inheritdoc cref="Accepted{T}"/>
public sealed record Accepted(string? Location = null) : IAnswer
{
    int IAnswer.Status => 202;

    object? IAnswer.Body => null;
}
