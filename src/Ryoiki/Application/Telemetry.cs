using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;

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

    private static readonly Gauge<int> Waiting = Meter.CreateGauge<int>("ryoiki.queue.waiting", "{item}", "Events and jobs that are due.");

    private static readonly Gauge<int> Dead = Meter.CreateGauge<int>("ryoiki.queue.dead", "{item}", "Events and jobs that were given up.");

    /// <summary>Whether anyone collects the state of queues, which has to be read from the database.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool CountsQueues => Waiting.Enabled || Dead.Enabled;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Count(QueueStatus status)
    {
        KeyValuePair<string, object?>[] tags = [new("ryoiki.module", status.Module), new("ryoiki.queue", status.Queue)];
        Waiting.Record(status.Waiting, tags);
        Dead.Record(status.Dead, tags);
    }

    /// <summary>The current trace, to be stored with work that continues it later.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string? TraceParent => Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current.Id : null;

    /// <summary>Adds a property with <see cref="TracedAttribute"/> to the current trace, if someone collects it.</summary>
    /// <param name="name">How the property is called in it.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Trace(string name, object? value)
    {
        // Without anyone who listens the current one is not ours, for example that of the request.
        if (value is not null && Activity.Current is { IsAllDataRequested: true } current && current.Source == Source)
        {
            current.SetTag($"ryoiki.message.{name}", Readable(value));
        }
    }

    /// <summary>The same for each message of a batch.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void TraceAll(string name, IEnumerable<object?> values)
    {
        if (Activity.Current is { IsAllDataRequested: true } current && current.Source == Source)
        {
            current.SetTag($"ryoiki.message.{name}", values.OfType<object>().Select(value => $"{Readable(value)}").Distinct().ToArray());
        }
    }

    private static object Readable(object value) => value switch
    {
        bool or int or long or double => value,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => $"{value}",
    };

    internal static async Task<Result<TResponse>> Feature<TResponse>(string module, string feature, Next<Result<TResponse>> run)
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
    /// <param name="others">What caused the rest of a batch, which is only linked, because it can be part of one trace only.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static async Task<Delivery> Background(
        string module, string name, string? traceParent, Func<Task<Delivery>> run, IReadOnlyList<string?>? others = null)
    {
        ActivityContext.TryParse(traceParent, null, isRemote: true, out var cause);
        using var activity = Source.StartActivity($"{module} {name}", ActivityKind.Consumer, cause, links: Links());
        activity?.SetTag("ryoiki.batch", others?.Count + 1);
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

        IEnumerable<ActivityLink> Links()
        {
            foreach (var other in others?.Distinct() ?? [])
            {
                if (other != traceParent && ActivityContext.TryParse(other, null, isRemote: true, out var linked))
                {
                    yield return new ActivityLink(linked);
                }
            }
        }
    }

    private static void Failed(Activity? activity, Exception exception)
    {
        activity?.AddException(exception);
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
    }
}
