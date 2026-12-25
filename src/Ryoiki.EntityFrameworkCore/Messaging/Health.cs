using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ryoiki.EntityFrameworkCore;

public static class HealthCheckExtensions
{
    /// <summary>Reports events and jobs that were given up, or that should have run by now, in any module, and queues that this host has paused.</summary>
    /// <param name="overdueAfter">How late work may be. Five minutes if left out.</param>
    public static IHealthChecksBuilder AddRyoiki(this IHealthChecksBuilder builder, TimeSpan? overdueAfter = null) =>
        builder.Add(new HealthCheckRegistration(
            "ryoiki",
            provider => new QueueHealthCheck(provider.GetServices<IOperations>(), overdueAfter ?? TimeSpan.FromMinutes(5)),
            HealthStatus.Degraded,
            tags: null));
}

internal sealed class QueueHealthCheck(IEnumerable<IOperations> modules, TimeSpan overdueAfter) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>();
        List<string> problems = [];
        foreach (var module in modules)
        {
            foreach (var status in await module.Queues(overdueAfter, cancellationToken))
            {
                var queue = $"{status.Module}.{status.Queue}";
                data[$"{queue}.dead"] = status.Dead;
                data[$"{queue}.overdue"] = status.Overdue;
                if (status.Dead + status.Overdue > 0)
                {
                    problems.Add($"{queue}: {status.Dead} dead, {status.Overdue} overdue");
                }

                if (status.PausedUntil is { } until)
                {
                    data[$"{queue}.pausedUntil"] = until;
                    problems.Add($"{queue}: paused until {until:u}");
                }
            }
        }

        return problems.Count == 0
            ? HealthCheckResult.Healthy(data: data)
            : new HealthCheckResult(context.Registration.FailureStatus, string.Join("; ", problems), data: data);
    }
}
