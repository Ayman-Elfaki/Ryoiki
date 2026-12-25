using Microsoft.EntityFrameworkCore;
using Ryoiki;

namespace Notes;

[Feature(Verb.Post, "/notes"), Public]
public static partial class WriteNote
{
    public sealed partial record Command(Title Title);

    public sealed record Response(NoteId Id);

    static Decision<Note.Written> Handle(Command command) => Note.Write(NoteId.New(), command.Title);

    static Created<Response> Respond(Note.Written note) => new($"/notes/{note.Id}", new(note.Id));
}

[Feature(Verb.Post, "/notes/{id}/archive"), Public]
public static partial class ArchiveNote
{
    public sealed partial record Command(NoteId Id);

    static Decision<Note.Archived> Handle(Command command, [Load] Note.Written note, TimeProvider clock) =>
        note.Archive(clock.GetUtcNow());
}

[Feature(Verb.Get, "/notes/{id}"), Public]
public static partial class GetNote
{
    public sealed partial record Query(NoteId Id);

    public sealed record Response(NoteId Id, string State, Title Title);

    static async Task<Result<Response>> Handle(Query query, NotesDb.Reads reads, CancellationToken cancellationToken) =>
        await reads.Notes
            .Where(row => row.Id == query.Id)
            .Select(row => new Response(row.Id, row.State, row.Title))
            .SingleOrDefaultAsync(cancellationToken) is { } note ? note : new Error.NotFound("note");
}

[On]
public static partial class AnnounceArchivedNote
{
    static void Handle(NoteArchived archived, ILoggerFactory loggers) =>
        loggers.CreateLogger("Notes").LogInformation("{Title} was archived.", archived.Title);
}
