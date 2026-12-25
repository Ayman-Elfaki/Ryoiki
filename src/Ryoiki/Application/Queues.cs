namespace Ryoiki;

/// <summary>A queue that can be drained step by step. How full it is says <see cref="IOperations.Queues"/>.</summary>
public interface IModulePump
{
    /// <summary>Processes one batch of due work and returns how many items it settled.</summary>
    Task<int> RunOnce(CancellationToken cancellationToken);
}
