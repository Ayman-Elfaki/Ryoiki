namespace Ryoiki;

/// <summary>Why something did not happen. Expected failures are values, never exceptions.</summary>
public closed record Error(string Code, string Message)
{
    /// <summary>The input was malformed. Holds every violation, not just the first.</summary>
    public sealed record Validation(IReadOnlyList<Violation> Violations)
        : Error("validation", "The request is invalid.")
    {
        public Validation(string path, string message) : this([new Violation(path, message)])
        {
        }
    }

    public sealed record NotFound(string What) : Error("not_found", $"No matching {What} was found.");

    public sealed record Conflict(string Reason) : Error("conflict", Reason);

    public sealed record Forbidden() : Error("forbidden", "You are not allowed to do this.");

    public sealed record Unexpected(string Detail) : Error("unexpected", Detail);
}

/// <summary>One invalid input, located by its JSON path.</summary>
public sealed record Violation(string Path, string Message);

/// <summary>A business rule said no. Use it directly or derive from it.</summary>
public record DomainError(string Code, string Message) : Error(Code, Message);
