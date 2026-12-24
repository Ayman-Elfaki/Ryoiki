using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Ryoiki;

/// <summary>
/// Traces and metrics of features, events and jobs. Collect them with <c>AddSource(Telemetry.Name)</c> and
/// <c>AddMeter(Telemetry.Name)</c> in OpenTelemetry.
/// </summary>
public static class Telemetry
{
    /// <summary>The name of both the activity source and the meter.</summary>
    public const string Name = "Ryoiki";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);

    private static readonly Histogram<double> Features = Meter.CreateHistogram<double>(
        "ryoiki.feature.duration", "s", "How long features take.");

    private static readonly Histogram<double> Work = Meter.CreateHistogram<double>(
        "ryoiki.work.duration", "s", "How long events and jobs take.");

    /// <summary>The current trace, to be stored with work that continues it later.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string? TraceParent => Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current.Id : null;

    internal static async Task<Result<TResponse>> Feature<TResponse>(string module, string feature, Next<TResponse> run)
        where TResponse : notnull
    {
        using var activity = Source.StartActivity($"{module}.{feature}");
        var started = Stopwatch.GetTimestamp();
        var outcome = "exception";
        try
        {
            var result = await run();
            outcome = result.TryGetValue(out Error? error) ? error.Code : "ok";
            if (error is Error.Unexpected)
            {
                activity?.SetStatus(ActivityStatusCode.Error, error.Message);
            }

            return result;
        }
        catch (Exception exception)
        {
            Failed(activity, exception);
            throw;
        }
        finally
        {
            activity?.SetTag("ryoiki.outcome", outcome);
            Features.Record(
                Stopwatch.GetElapsedTime(started).TotalSeconds,
                new("ryoiki.module", module), new("ryoiki.feature", feature), new("ryoiki.outcome", outcome));
        }
    }

    /// <summary>Runs one event or job as part of the trace that caused it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static async Task<Delivery> Background(string module, string name, string? traceParent, Func<Task<Delivery>> run)
    {
        ActivityContext.TryParse(traceParent, null, isRemote: true, out var cause);
        using var activity = Source.StartActivity($"{module} {name}", ActivityKind.Consumer, cause);
        var started = Stopwatch.GetTimestamp();
        var outcome = "exception";
        try
        {
            var delivery = await run();
            (outcome, var problem) = delivery switch
            {
                Delivery.Done { Skipped: not null } => ("skipped", null),
                Delivery.Done => ("done", null),
                Delivery.Retry retry => ("retry", retry.Reason),
                Delivery.Dead dead => ("dead", dead.Reason),
            };
            if (problem is not null)
            {
                activity?.SetStatus(ActivityStatusCode.Error, problem);
            }

            return delivery;
        }
        catch (Exception exception)
        {
            Failed(activity, exception);
            throw;
        }
        finally
        {
            activity?.SetTag("ryoiki.outcome", outcome);
            Work.Record(
                Stopwatch.GetElapsedTime(started).TotalSeconds,
                new("ryoiki.module", module), new("ryoiki.work", name), new("ryoiki.outcome", outcome));
        }
    }

    private static void Failed(Activity? activity, Exception exception)
    {
        activity?.AddException(exception);
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
    }
}
