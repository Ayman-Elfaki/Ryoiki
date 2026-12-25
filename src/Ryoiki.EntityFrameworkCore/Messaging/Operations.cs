namespace Ryoiki.EntityFrameworkCore;

/// <summary>Puts together what the parts of a module know.</summary>
/// <param name="queues">Those that run, because only they know whether this host has paused them.</param>
internal sealed class Operations<TDb>(string module, IReadOnlyList<IQueueControl> queues, IDeadWork events, IDeadWork jobs, Schedules<TDb> schedules) : IOperations
    where TDb : ModuleDbContext
{
    public string Module => module;

    public async Task<IReadOnlyList<QueueStatus>> Queues(TimeSpan overdueAfter, CancellationToken cancellationToken)
    {
        var all = new List<QueueStatus>(queues.Count);
        foreach (var queue in queues)
        {
            all.Add(await queue.GetStatus(overdueAfter, cancellationToken));
        }

        return all;
    }

    public Task<Result<Page<DeadItem>>> Dead(
        WorkType type, DeadFilter filter, Cursor? cursor, int size, bool withTotal, CancellationToken cancellationToken) =>
        Of(type).List(filter, cursor, size, withTotal, cancellationToken);

    public Task<Result<IReadOnlyList<DeadGroup>>> DeadGroups(WorkType type, DeadFilter filter, CancellationToken cancellationToken) =>
        Of(type).Groups(filter, cancellationToken);

    public Task<Result<int>> Retry(WorkType type, DeadFilter filter, CancellationToken cancellationToken) => Of(type).Retry(filter, cancellationToken);

    public Task<Result> Retry(WorkType type, Guid id, string payload, CancellationToken cancellationToken) =>
        Of(type).Retry(id, payload, cancellationToken);

    public Task<Result<int>> Discard(WorkType type, DeadFilter filter, CancellationToken cancellationToken) => Of(type).Discard(filter, cancellationToken);

    public Task<IReadOnlyList<Schedule>> Schedules(CancellationToken cancellationToken) => schedules.List(cancellationToken);

    public Task<Result> Pause(string job, CancellationToken cancellationToken) => schedules.Pause(job, cancellationToken);

    public Task<Result> Resume(string job, CancellationToken cancellationToken) => schedules.Resume(job, cancellationToken);

    public Task<Result> Trigger(string job, CancellationToken cancellationToken) => schedules.Trigger(job, cancellationToken);

    private IDeadWork Of(WorkType type) => type switch
    {
        WorkType.Event => events,
        WorkType.Job => jobs,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
