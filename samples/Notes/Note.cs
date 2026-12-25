using Ryoiki;

namespace Notes;

[Id]
public readonly partial record struct NoteId;

[Value<string>(MaxLength = 100)]
public sealed partial record Title;

[Event("notes.note-archived")]
public sealed partial record NoteArchived(NoteId NoteId, Title Title);

[Aggregate]
public closed partial record Note(NoteId Id)
{
    public static Decision<Written> Write(NoteId id, Title title) => new Written(id, title);

    public sealed partial record Written(NoteId Id, Title Title) : Note(Id)
    {
        public Decision<Written> Rename(Title title) => this with { Title = title };

        public Decision<Archived> Archive(DateTimeOffset at) =>
            new Archived(Id, Title, at).Raise(new NoteArchived(Id, Title));
    }

    public sealed partial record Archived(NoteId Id, Title Title, DateTimeOffset At) : Note(Id);
}
