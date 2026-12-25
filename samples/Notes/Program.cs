using Microsoft.EntityFrameworkCore;
using Notes;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

[assembly: RyoikiHost]

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("notes")
    ?? "Host=localhost;Port=5433;Username=postgres;Password=postgres;Database=notes";

// The workers look for something to do every second. Without this, each look is in the log.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

builder.Services.AddRyoiki(ryoiki => ryoiki.UseDatabase((options, schema) => options.UseNpgsql(connection)));

var app = builder.Build();

// Good enough to try things out. A real application uses migrations.
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<NotesDb>().Database.EnsureCreatedAsync();
}

app.MapRyoiki();
app.Run();
