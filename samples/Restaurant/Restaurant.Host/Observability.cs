using System.Diagnostics;
using OpenTelemetry.Trace;

namespace Restaurant.Host;

/// <summary>
/// The workers look for work every second. Those queries belong to no request, event or job, and are left out. A query
/// that does belong to one follows its parent and is kept.
/// </summary>
internal sealed class WithoutPolling : Sampler
{
    public override SamplingResult ShouldSample(in SamplingParameters parameters) => new(
        parameters.Kind == ActivityKind.Client ? SamplingDecision.Drop : SamplingDecision.RecordAndSample);
}
