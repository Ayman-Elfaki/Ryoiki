using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using OpenTelemetry.Trace;
using Ryoiki;
using Ryoiki.AspNetCore;

namespace Shop.Host;

/// <summary>Adds the trace to every problem, so that whoever reports one can say which it was.</summary>
internal sealed class TracedErrorMapper : IErrorMapper
{
    private readonly ErrorMapper _default = new();

    public ProblemDetails Map(Error error)
    {
        var problem = _default.Map(error);
        problem.Extensions["traceId"] = Activity.Current?.TraceId.ToString();
        return problem;
    }
}

/// <summary>
/// The workers look for work every second. Those queries belong to no request, event or job, and are left out. A query
/// that does belong to one follows its parent and is kept.
/// </summary>
internal sealed class WithoutPolling : Sampler
{
    public override SamplingResult ShouldSample(in SamplingParameters parameters) => new(
        parameters.Kind == ActivityKind.Client ? SamplingDecision.Drop : SamplingDecision.RecordAndSample);
}
