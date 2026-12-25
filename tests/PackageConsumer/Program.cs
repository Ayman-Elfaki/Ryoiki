using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ryoiki;
using Ryoiki.AspNetCore;
using Ryoiki.EntityFrameworkCore;

[assembly: RyoikiHost]

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddRyoiki(ryoiki => ryoiki
    .UseDatabase((options, _) => options.UseNpgsql("Host=localhost;Database=never_opened"))
    .ConfigureWorkers(workers => workers.Enabled = false));
builder.Services.AddOpenApi(options => options.AddRyoiki());

var app = builder.Build();
app.MapRyoiki();
app.MapOpenApi();
await app.StartAsync();

await using (var scope = app.Services.CreateAsyncScope())
{
    var script = scope.ServiceProvider.GetRequiredService<NotesDb>().Database.GenerateCreateScript();
    Expect(script.Contains("CREATE TABLE notes.notes"), "the generated model has a table for the aggregate");
    Expect(script.Contains("heading") && !script.Contains(" title "), "a column keeps the name that its configuration gave it");
}

using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
var invalid = await client.PostAsJsonAsync("/notes", new { title = "" });
Expect(invalid.StatusCode == HttpStatusCode.BadRequest, "an invalid title is a bad request");
var valid = await client.PostAsJsonAsync("/shout", new { title = "hello" });
Expect(await valid.Content.ReadAsStringAsync() == "\"HELLO\"", "a valid title reaches the handler");

var described = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json")).RootElement
    .GetProperty("components").GetProperty("schemas").GetProperty("Title");
Expect(described.GetProperty("maxLength").GetInt32() == 100 && described.GetProperty("minLength").GetInt32() == 1
    && described.GetProperty("pattern").GetString() == "^[^<>]*$", "OpenAPI describes the rules of a value");

Console.WriteLine("The packages work.");
await app.StopAsync();
return 0;

static void Expect(bool condition, string what)
{
    if (!condition)
    {
        throw new InvalidOperationException($"Expected that {what}.");
    }
}

[Module("notes")]
public static partial class NotesModule;

public sealed partial class NotesDb(DbContextOptions<NotesDb> options) : ModuleDbContext(options);

internal sealed class NoteConfiguration : IEntityTypeConfiguration<NoteRow>
{
    public void Configure(EntityTypeBuilder<NoteRow> note) => note.Property(row => row.Title).HasColumnName("heading");
}

[Id]
public readonly partial record struct NoteId;

[Value<string>(MaxLength = 100, Pattern = "^[^<>]*$")]
public sealed partial record Title;

[Aggregate]
public closed partial record Note(NoteId Id)
{
    public static Decision<Written> Write(NoteId id, Title title) => new Written(id, title);

    public sealed partial record Written(NoteId Id, Title Title) : Note(Id)
    {
        public Decision<Archived> Archive() => new Archived(Id);
    }

    public sealed partial record Archived(NoteId Id) : Note(Id);
}

[Feature(Verb.Post, "/notes"), Public]
public static partial class WriteNote
{
    public sealed partial record Command(Title Title);

    static Decision<Note.Written> Handle(Command command) => Note.Write(NoteId.New(), command.Title);
}

[Feature(Verb.Post, "/shout"), Public]
public static partial class Shout
{
    public sealed partial record Command(Title Title);

    static Result<string> Handle(Command command) => command.Title.Value.ToUpperInvariant();
}

#if ILLEGAL
// Built only by eng/test-packages.ps1, which expects exactly these two errors.
public static class Illegal
{
    public static Note Forge(NoteId id) => new Note.Archived(id);

    public static string Forget(Note note) => note switch { Note.Written => "written" };
}
#endif
