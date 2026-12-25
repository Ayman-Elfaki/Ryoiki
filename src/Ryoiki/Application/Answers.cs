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

/// <summary>
/// Answers a request with a file instead of JSON. Only for a feature with a route that reads. A client can ask for a part of it, and gets
/// a 304 if it already has what <see cref="ETag"/> or <see cref="LastModified"/> says.
/// </summary>
public sealed record FileAnswer
{
    private FileAnswer(ReadOnlyMemory<byte> bytes, Stream? stream, string contentType, string? name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        (Bytes, Stream, ContentType, Name) = (bytes, stream, contentType, name);
    }

    /// <summary>What is in the file, unless it is a <see cref="Stream"/>.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>What is in the file, if it does not fit into memory. Null if the <see cref="Bytes"/> are there.</summary>
    public Stream? Stream { get; }

    /// <summary>Such as <c>application/pdf</c>, or <c>text/csv; charset=utf-8</c>.</summary>
    public string ContentType { get; }

    /// <summary>The name under which a browser saves the file. Null if it should show it instead.</summary>
    public string? Name { get; }

    /// <summary>Any text that changes whenever the file does, such as its hash or a version.</summary>
    public string? ETag { get; init; }

    /// <summary>When the file has changed last. HTTP only knows whole seconds.</summary>
    public DateTimeOffset? LastModified { get; init; }

    /// <param name="contentType">Such as <c>application/pdf</c>.</param>
    /// <param name="name">The name under which a browser saves the file. Without one it shows it if it can.</param>
    public static FileAnswer From(ReadOnlyMemory<byte> bytes, string contentType, string? name = null) => new(bytes, null, contentType, name);

    /// <param name="stream">It is disposed when the response is over. Only one that can seek can be sent in parts.</param>
    /// <param name="contentType">Such as <c>video/mp4</c>.</param>
    /// <param name="name">The name under which a browser saves the file. Without one it shows it if it can.</param>
    public static FileAnswer From(Stream stream, string contentType, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new(default, stream, contentType, name);
    }
}
