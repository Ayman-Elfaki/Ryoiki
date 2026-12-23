using System.Text.Json;

namespace Ryoiki.Testing;

/// <summary>Thrown when an expectation is not met. Every test framework reports it as a failure.</summary>
public sealed class ExpectationException(string message) : Exception(message);

public static class DecisionAssertions
{
    /// <summary>Returns the new state, or fails with the error the aggregate gave.</summary>
    public static T ShouldBeAccepted<T>(this Decision<T> decision) where T : class => decision.ShouldBeAccepted(out _);

    /// <inheritdoc cref="ShouldBeAccepted{T}(Decision{T})"/>
    public static T ShouldBeAccepted<T>(this Decision<T> decision, out IReadOnlyList<IEvent> events) where T : class
    {
        switch (decision)
        {
            case Decision<T>.Accepted accepted:
                events = accepted.Events;
                return accepted.State;
            case Decision<T>.Rejected rejected:
                throw new ExpectationException($"Expected a {typeof(T).Name}, but it was rejected: {rejected.Error}");
            default:
                throw new ArgumentNullException(nameof(decision));
        }
    }

    /// <summary>Returns the error, or fails because the decision was accepted or rejected for another reason.</summary>
    public static TError ShouldBeRejected<TError>(this object decision) where TError : Error =>
        decision.GetType() is { Name: "Rejected" } type && type.GetProperty("Error")?.GetValue(decision) is Error error
            ? error as TError ?? throw new ExpectationException($"Expected {typeof(TError).Name}, but got: {error}")
            : throw new ExpectationException($"Expected {typeof(TError).Name}, but got: {decision}");
}

/// <summary>
/// Compares domain objects by content. Their own equality only looks at identity, which is right for the domain but too
/// weak for a test.
/// </summary>
public static class StructuralComparison
{
    public static bool HasSameContentAs<T>(this T actual, T expected) where T : class =>
        actual.GetType() == expected.GetType() && Content(actual) == Content(expected);

    public static void ShouldHaveSameContentAs<T>(this T actual, T expected) where T : class
    {
        if (!actual.HasSameContentAs(expected))
        {
            throw new ExpectationException(
                $"Expected {expected.GetType().Name} {Content(expected)}\nbut got  {actual.GetType().Name} {Content(actual)}");
        }
    }

    private static string Content(object value) => JsonSerializer.Serialize(value, value.GetType());
}
