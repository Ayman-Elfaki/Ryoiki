using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Ryoiki.AspNetCore;

/// <summary>Turns errors into problem responses. Register your own to change them.</summary>
public interface IErrorMapper
{
    ProblemDetails Map(Error error);
}

/// <summary>The default mapping. Details of unexpected errors stay on the server.</summary>
public sealed class ErrorMapper : IErrorMapper
{
    public ProblemDetails Map(Error error)
    {
        var problem = error switch
        {
            Error.Validation validation => new HttpValidationProblemDetails(validation.Violations
                .GroupBy(violation => violation.Path)
                .ToDictionary(group => group.Key, group => group.Select(violation => violation.Message).ToArray()))
            {
                Status = StatusCodes.Status400BadRequest,
                Title = error.Message,
            },
            Error.Forbidden => Problem(StatusCodes.Status403Forbidden, error.Message),
            Error.NotFound => Problem(StatusCodes.Status404NotFound, error.Message),
            Error.Conflict { Code: Error.Conflict.PreconditionFailed } => Problem(StatusCodes.Status412PreconditionFailed, error.Message),
            Error.Conflict => Problem(StatusCodes.Status409Conflict, error.Message),
            DomainError => Problem(StatusCodes.Status422UnprocessableEntity, error.Message),
            Error.Unexpected => Problem(StatusCodes.Status500InternalServerError, "Something went wrong."),
        };
        problem.Extensions["code"] = error.Code;
        return problem;
    }

    private static ProblemDetails Problem(int status, string title) => new() { Status = status, Title = title };
}
