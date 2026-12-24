using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct BackupId;

[Event("boards.backup_asked", Key = nameof(BackupId))]
public sealed partial record BackupAsked(BackupId BackupId, IReadOnlyList<string> Files);

[Event("boards.file_saved", Key = nameof(BackupId))]
public sealed partial record FileSaved(BackupId BackupId, string File, int Bytes);

[Event("boards.file_lost", Key = nameof(BackupId))]
public sealed partial record FileLost(BackupId BackupId, string File);

[Event("boards.backup_ended")]
public sealed partial record BackupEnded(BackupId BackupId);

/// <summary>Waits for an answer about each of its files. They come in any order, and many at once.</summary>
[Workflow(History = true)]
public closed partial record Backup(BackupId Id)
{
    [On]
    public static Decision<Backup> Begin(BackupAsked asked) => Next(new(asked.BackupId, asked.Files, 0, 0, []));

    private static Decision<Backup> Next(Copying copying)
    {
        if (copying.Waiting.Count > 0)
        {
            return copying;
        }

        Decision<Backup> ended = new Ended(copying.Id, copying.Saved, copying.Bytes, copying.Lost);
        return ended.Raise(new BackupEnded(copying.Id));
    }

    public sealed partial record Copying(BackupId Id, IReadOnlyList<string> Waiting, int Saved, long Bytes, IReadOnlyList<string> Lost) : Backup(Id)
    {
        /// <summary>Someone may say the same again.</summary>
        [On(IfLate = Otherwise.Ignore)]
        public Decision<Backup> Save(FileSaved saved) => Waiting.Contains(saved.File)
            ? Next(this with { Waiting = Without(saved.File), Saved = Saved + 1, Bytes = Bytes + saved.Bytes })
            : this;

        [On(IfLate = Otherwise.Ignore)]
        public Decision<Backup> Lose(FileLost lost) => Waiting.Contains(lost.File)
            ? Next(this with { Waiting = Without(lost.File), Lost = [.. Lost, lost.File] })
            : this;

        private IReadOnlyList<string> Without(string file) => [.. Waiting.Where(one => one != file)];
    }

    public sealed partial record Ended(BackupId Id, int Saved, long Bytes, IReadOnlyList<string> Lost) : Backup(Id);
}
