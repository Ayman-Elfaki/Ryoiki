using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki;

/// <summary>Runs event handlers and jobs inside their behaviors. Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WorkRuntime
{
    /// <summary>What runs in this scope, for behaviors. A handler that is called directly has no name.</summary>
    public static WorkInfo Current(IServiceProvider services) => services.GetService<WorkContext>()?.Work ?? new WorkInfo("", 1);

    /// <summary>
    /// Whatever a handler or job staged before it failed or threw is forgotten, because a behavior around it could commit something
    /// of its own afterwards and would save it as well.
    /// </summary>
    public static async Task<Delivery> Run(IUnitOfWork? unitOfWork, NextWork run)
    {
        var succeeded = false;
        try
        {
            var delivery = await run();
            succeeded = delivery is Delivery.Done { Skipped: null };
            return delivery;
        }
        finally
        {
            if (!succeeded)
            {
                unitOfWork?.Discard();
            }
        }
    }
}
