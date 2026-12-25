using Ryoiki;

namespace Restaurant.Floor.Contracts;

[Id]
public readonly partial record struct TableId;

[Value<string>(MaxLength = 20)]
public sealed partial record TableLabel;

/// <summary>How many people come, or how many a table has room for.</summary>
[Value<int>(Min = 1, Max = 12)]
public sealed partial record PartySize;

/// <summary>Nobody can sit there any more, so whoever was promised this table needs another one.</summary>
[Event("floor.table-closed", Key = nameof(TableId))]
public sealed partial record TableClosed([Traced] TableId TableId);

[Event("floor.table-opened", Key = nameof(TableId))]
public sealed partial record TableOpened([Traced] TableId TableId);

public sealed record TableItem(TableId Id, TableLabel Label, PartySize Seats, bool IsInService);

/// <summary>What other modules may ask the floor directly.</summary>
public interface IFloorLookup
{
    /// <summary>All tables, the smallest first.</summary>
    Task<IReadOnlyList<TableItem>> Tables(CancellationToken cancellationToken);
}
