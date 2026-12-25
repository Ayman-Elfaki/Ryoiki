using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// Lets child entities move from one parent to another within a unit of work. The row moves along, because EF Core tracks
/// only one per key. It has to leave its old parent for that: an entity in two places would disappear from one of them
/// without a word, so that is an error. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ChildRows
{
    private readonly ModuleDbContext _db;

    /// <summary>The rows that got a new parent, each with the list it has to leave.</summary>
    private readonly Dictionary<IEntityRow, object> _moved = new(ReferenceEqualityComparer.Instance);

    /// <summary>The rows that are new, which EF Core only knows once it has looked for changes. That takes long with many rows.</summary>
    private readonly HashSet<(Type Row, object Id)> _created = [];

    /// <summary>The lists that already match their entities.</summary>
    private readonly HashSet<object> _synced = new(ReferenceEqualityComparer.Instance);

    /// <summary>The rows that may have changed, each after its parent.</summary>
    private readonly List<IRow> _touched = [];

    /// <summary>How many rows EF Core knew when they were last counted. It only decides what is faster, so it need not be exact.</summary>
    private int? _tracked;

    internal ChildRows(ModuleDbContext db)
    {
        _db = db;

        // A row that left its parent may still find a new one before everything is saved.
        db.ChangeTracker.DeleteOrphansTiming = CascadeTiming.OnSaveChanges;
        db.ChangeTracker.CascadeDeleteTiming = CascadeTiming.OnSaveChanges;
    }

    /// <summary>The row of an entity that had another parent until now, or null when the entity is new.</summary>
    public TRow? Move<TRow, TId>(TId id) where TRow : class, IEntityRow where TId : struct
    {
        var entry = Undetected(() => _db.Set<TRow>().Local.FindEntry(id));
        if (entry is null)
        {
            if (_created.Add((typeof(TRow), id)))
            {
                return null;
            }

            // Another decision has already added it.
            entry = _db.Set<TRow>().Local.FindEntry(id);
            if (entry is null)
            {
                return null;
            }
        }

        var row = entry.Entity;
        if (entry.State == EntityState.Added || Undetected(() => FormerList(entry)) is not { } former
            || (_synced.Contains(former) && ((IEnumerable<TRow>)former).Contains(row)) || !_moved.TryAdd(row, former))
        {
            throw InTwoPlaces(row);
        }

        return row;
    }

    internal bool HasMoved(IEntityRow row) => _moved.ContainsKey(row);

    internal void Stays(IEntityRow row)
    {
        if (HasMoved(row))
        {
            throw InTwoPlaces(row);
        }
    }

    internal void Touches(IRow row) => _touched.Add(row);

    /// <summary>
    /// Has EF Core look for changes. It would look at everything it tracks, for each of many decisions that commit one by one. But for a
    /// single row it also looks at the parent with all of its children, so with many of them everything at once is faster.
    /// </summary>
    internal void DetectChanges()
    {
        var tracker = _db.ChangeTracker;
        var effort = (long)_touched.Count * _touched.Count;
        if (!(effort < _tracked))
        {
            // Something may have been loaded since then.
            _tracked = tracker.GetEntriesForState(added: true, modified: true, deleted: true, unchanged: true).Count();
        }

        if (_moved.Count > 0 || effort >= _tracked)
        {
            tracker.DetectChanges();
            return;
        }

        Undetected(() =>
        {
            foreach (var row in _touched)
            {
                _db.Entry((object)row).DetectChanges();
            }

            return true;
        });
    }

    internal void Synced(object rows) => _synced.Add(rows);

    /// <summary>Whether every row has left its old parent can only be known when all decisions are staged.</summary>
    internal void Finish()
    {
        if (_moved.FirstOrDefault(moved => !_synced.Contains(moved.Value)).Key is { } row)
        {
            throw InTwoPlaces(row);
        }
    }

    internal void Clear()
    {
        _moved.Clear();
        _created.Clear();
        _synced.Clear();
        _touched.Clear();
    }

    private object? FormerList<TRow>(EntityEntry<TRow> entry) where TRow : class
    {
        var parent = entry.Metadata.GetForeignKeys().Single(key => key.Properties is [{ Name: "ParentId" }]);
        var id = entry.Property(parent.Properties[0].Name).OriginalValue;
        return _db.ChangeTracker.Entries()
            .FirstOrDefault(other => other.Metadata == parent.PrincipalEntityType && Equals(other.Property("Id").CurrentValue, id))
            ?.Collection(parent.PrincipalToDependent!.Name).CurrentValue;
    }

    /// <summary>Looks something up without EF Core reacting to changes that are only half made.</summary>
    internal T Undetected<T>(Func<T> look)
    {
        var tracker = _db.ChangeTracker;
        var detects = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            return look();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detects;
        }
    }

    private InvalidOperationException InTwoPlaces(IEntityRow row) => new(
        $"An entity stored as {row.GetType().Name} would have two parents. Remove it from the old one in the same commit, or give the copy an ID of its own.");
}
