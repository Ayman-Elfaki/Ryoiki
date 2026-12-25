using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;

namespace Ryoiki;

/// <summary>What happens to an event or job that failed.</summary>
public enum Reaction
{
    /// <summary>Try it again later, until attempts run out. The same as without a rule, for an exception to a wider one.</summary>
    Retry,

    /// <summary>Keep it as dead at once, because it would only fail again.</summary>
    GiveUp,

    /// <summary>Count it as done, because it does not matter.</summary>
    Skip,

    /// <summary>Try it again later, and let everything else in its queue wait as well, because it would fail the same way.</summary>
    Pause,
}

/// <summary>Why an event or job failed.</summary>
/// <param name="Code">The code of the error, or the name of the exception's type.</param>
public sealed record Failure(string Code, string Message)
{
    /// <summary>The code when work was given up and nobody knows more than that.</summary>
    public const string Unknown = "gave_up";

    /// <summary>The first method outside the framework that the exception came through. Null for an error, or if there is none.</summary>
    public string? Origin { get; init; }

    /// <summary>The same for all failures that have the same cause.</summary>
    public string Kind => Origin is null ? Code : $"{Code} at {Origin}";

    public static Failure From(Error error) => new(error.Code, error.Message);

    public static Failure From(Exception exception) => new(exception.GetType().Name, exception.Message) { Origin = OriginOf(exception) };

    public override string ToString() => $"{Code}: {Message}";

    private static string? OriginOf(Exception exception)
    {
        foreach (var method in new StackTrace(exception).GetFrames().Select(frame => frame.GetMethod()))
        {
            if (method?.DeclaringType is not { } type || IsFramework(type.Assembly))
            {
                continue;
            }

            // The compiler moves async methods and lambdas to types and methods of its own, such as <Handle>d__0.
            var name = method.Name;
            while (type.Name.StartsWith('<') && type.DeclaringType is { } outer)
            {
                (name, type) = (name.StartsWith('<') ? name : type.Name, outer);
            }

            return $"{type.FullName}.{(name.StartsWith('<') && name.IndexOf('>') is > 1 and var end ? name[1..end] : name)}";
        }

        return null;
    }

    private static bool IsFramework(Assembly assembly) => assembly.GetName().Name is not { } name
        || name.Split('.')[0] is "System" or "Microsoft" or "netstandard"
        || name is "Ryoiki" or "Ryoiki.EntityFrameworkCore" or "Ryoiki.AspNetCore" or "Ryoiki.Testing";
}

/// <summary>What to do about one exception, or about the errors with one code. Declared with <c>[OnError]</c>.</summary>
/// <param name="Exception">Also stands for exceptions derived from it.</param>
/// <param name="Pause">How long the queue waits. Only for <see cref="Reaction.Pause"/>.</param>
public sealed record FailureRule(Reaction Reaction, Type? Exception = null, string? Code = null, TimeSpan? Pause = null);

/// <summary>The rules for all work of a host.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record HostFailureRules(IReadOnlyList<FailureRule> Rules);

/// <summary>Finds out what to do about a failure. A rule of the handler or job itself comes before those of the host.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FailureRuntime
{
    /// <summary>The rule for the most specific type counts. What the exception wraps does not: it is often not about this work.</summary>
    /// <param name="hasSecret">Whether the work is about a <c>[Secret]</c>, so that no message may be kept.</param>
    public static Delivery React(Exception exception, bool hasSecret, IReadOnlyList<FailureRule>? own = null, IReadOnlyList<FailureRule>? host = null)
    {
        var delivery = Apply(Failure.From(exception), Find(own ?? []) ?? Find(host ?? []));
        return hasSecret ? WithoutMessage(delivery) : delivery;

        FailureRule? Find(IReadOnlyList<FailureRule> rules) =>
            rules.Where(rule => rule.Exception?.IsInstanceOfType(exception) == true).MaxBy(rule => Depth(rule.Exception!));
    }

    /// <summary>Only errors are looked at. What has already been decided stays.</summary>
    /// <inheritdoc cref="React(Exception, bool, IReadOnlyList{FailureRule}?, IReadOnlyList{FailureRule}?)"/>
    public static Delivery React(Delivery delivery, bool hasSecret, IReadOnlyList<FailureRule>? own = null, IReadOnlyList<FailureRule>? host = null)
    {
        if (delivery is Delivery.Retry { Cause: { } cause } && (Find(own ?? []) ?? Find(host ?? [])) is { } rule)
        {
            delivery = Apply(cause, rule);
        }

        return hasSecret ? WithoutMessage(delivery) : delivery;

        FailureRule? Find(IReadOnlyList<FailureRule> rules) => rules.FirstOrDefault(rule => rule.Code == cause.Code);
    }

    /// <summary>
    /// Leaves out the messages of a delivery that failed, because whatever an exception or an error says can contain the secret that it
    /// is about. What was skipped on purpose keeps its reason, because nothing failed.
    /// </summary>
    private static Delivery WithoutMessage(Delivery delivery)
    {
        const string leftOut = "The message is left out, because it could contain a [Secret].";
        var cause = delivery.Cause is { } known ? known with { Message = leftOut } : null;
        var reason = cause is null ? leftOut : $"{cause}";
        return delivery switch
        {
            Delivery.Retry retry => retry with { Reason = reason, Cause = cause },
            Delivery.Dead dead => dead with { Reason = reason, Cause = cause },
            Delivery.Done { Skipped: not null, IsExpected: false } skipped => skipped with { Skipped = reason, Cause = cause },
            _ => delivery,
        };
    }

    private static Delivery Apply(Failure failure, FailureRule? rule) => rule?.Reaction switch
    {
        Reaction.GiveUp => new Delivery.Dead($"{failure}") { Cause = failure },
        Reaction.Skip => new Delivery.Done { Skipped = $"{failure}", Cause = failure },
        Reaction.Pause => new Delivery.Retry($"{failure}") { Cause = failure, Pause = rule.Pause },
        _ => new Delivery.Retry($"{failure}") { Cause = failure },
    };

    private static int Depth(Type? type)
    {
        var depth = 0;
        for (; type is not null; type = type.BaseType)
        {
            depth++;
        }

        return depth;
    }
}
