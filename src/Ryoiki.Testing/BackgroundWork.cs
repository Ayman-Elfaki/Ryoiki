using Microsoft.Extensions.DependencyInjection;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Testing;

/// <summary>Drives outboxes and jobs by hand. Turn the workers off with <c>ConfigureWorkers(w => w.Enabled = false)</c>.</summary>
public static class BackgroundWork
{
    /// <summary>Runs everything that is due in every module, including what that work causes in turn.</summary>
    /// <returns>How many events and jobs were processed.</returns>
    public static async Task<int> RunDueWork(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        const int limit = 1000;
        var pumps = services.GetServices<IModulePump>().ToList();
        var total = 0;
        for (var round = 0; round < limit; round++)
        {
            var settled = 0;
            foreach (var pump in pumps)
            {
                settled += await pump.RunOnce(cancellationToken);
            }

            if (settled == 0)
            {
                return total;
            }

            total += settled;
        }

        throw new ExpectationException($"Background work did not settle after {limit} rounds. Is an event raising itself?");
    }
}
