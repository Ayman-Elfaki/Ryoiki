#if ILLEGAL
// None of this compiles. eng/docs.ps1 builds it to quote the real errors on the page "What does not compile".
// Each case starts with "// case:" and gives exactly one error.
using Microsoft.EntityFrameworkCore;
using Ryoiki;

namespace Notes;

internal static class Illegal
{
    // case: Archive a note twice
    public static object ArchiveTwice(Note.Archived note, DateTimeOffset now) => note.Archive(now);

    // case: Create a state without asking the aggregate
    public static Note Forge(NoteId id, Title title) => new Note.Written(id, title);

    // case: Change a state from outside
    public static Note Edit(Note.Written note, Title title) => note with { Title = title };

    // case: Use an ID that identifies nothing
    public static NoteId Nobody() => default;

    // case: Forget a state
    public static string Describe(Note note) => note switch { Note.Written => "written" };

    // case: Forget that something can fail
    public static string Read(Result<Title> title) => title switch { Title parsed => parsed.Value };

    // case: Decide something and drop the decision
    public static void Drop(Note.Written note, DateTimeOffset now) => note.Archive(now);

    // case: Write to a table directly
    public static void Overwrite(NotesDb db, NoteRow row) => db.Remove(row);
}

// case: Forget to say who may call an endpoint
[Feature(Verb.Post, "/unprotected")]
public static partial class Unprotected
{
    static Result Handle() => Result.Ok;
}

// case: Save something in a query
[Feature(Verb.Get, "/surprise"), Public]
public static partial class Surprise
{
    static Decision<Note.Written> Handle() => throw new NotImplementedException();
}

// case: Name a placeholder that the message does not have
[Feature(Verb.Get, "/notes/{number}/title"), Public]
public static partial class Misspelled
{
    public sealed record Query(NoteId Id);

    static Result Handle(Query query) => Result.Ok;
}

// case: Ask the database for something that SQL cannot do
[Specification]
public sealed partial record Shouting
{
    private System.Linq.Expressions.Expression<Func<Note.Written, bool>> Criteria() =>
        note => note.Title.Value.Normalize() == "HELLO";
}
#endif
