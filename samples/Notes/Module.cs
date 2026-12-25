using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Notes;

[Module("notes")]
public static partial class NotesModule;

public sealed partial class NotesDb(DbContextOptions<NotesDb> options) : ModuleDbContext(options);
