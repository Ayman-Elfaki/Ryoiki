using System.ComponentModel;

namespace Ryoiki;

/// <summary>Runs event handlers and jobs inside their behaviors. Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WorkRuntime
{
    /// <summary>
    /// Whatever a handler or job staged before it failed or threw is forgotten, because a behavior around it could commit something
    /// of its own afterwards and would save it as well.
    /// </summary>
    public static async Task<Delivery> Run(IUnitOfWork? unitOfWork, Next<Delivery> run)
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
