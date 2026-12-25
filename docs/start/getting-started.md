---
title: Getting started
---

# Getting started

You will build a small application that keeps notes. It takes about 15 minutes and ends with a running HTTP API that stores its data in
PostgreSQL and reacts to an event in the background.

You do not need to know anything about Ryoiki, domain-driven design or source generators. You should be able to read C#.

## 1. What you need

- The [.NET 11 SDK](https://dotnet.microsoft.com/download), version 11.0.101 or later
- [Docker](https://www.docker.com/), for PostgreSQL
- PowerShell 7 (`pwsh`)
- Git

## 2. Build the packages

The packages are not on nuget.org yet. Get the source code and build them:

```powershell
git clone https://github.com/Ayman-Elfaki/Ryoiki
```

```powershell
pwsh Ryoiki/eng/test-packages.ps1
```

This takes a few minutes, because it also tries the packages out. They are in `Ryoiki/artifacts/packages` now.

## 3. Create the project

Next to the `Ryoiki` folder, create an empty web application:

```powershell
dotnet new web -o Notes
```

```powershell
cd Notes
```

Tell NuGet where to find the packages. Create a file `nuget.config` in the `Notes` folder:

```xml
<configuration>
  <packageSources>
    <add key="ryoiki" value="../Ryoiki/artifacts/packages" />
  </packageSources>
</configuration>
```

Then add the packages:

```powershell
dotnet add package Ryoiki.EntityFrameworkCore --version 0.1.0
```

```powershell
dotnet add package Ryoiki.AspNetCore --version 0.1.0
```

```powershell
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL --version 11.0.0
```

The generators and analyzers come along with them. There is nothing else to install.

Start a database:

```powershell
docker run --name notes-db -d -p 5433:5432 -e POSTGRES_PASSWORD=postgres postgres:18
```

## 4. Describe the domain

A note is written, can get another title, and is archived at some point. Create `Note.cs`:

[!code-csharp[](~/generated/notes-note.cs)]

Here is what each part means:

- **`[Id]`** makes a typed identity. A `NoteId` cannot be mixed up with the ID of anything else, and there is no empty one.
- **`[Value<string>]`** makes a type for text that follows rules. A `Title` that is blank or longer than 100 characters cannot exist, so nobody has to check again.
- **`[Event]`** says that something happened, for whoever wants to know.
- **`[Aggregate]`** is the note itself. It is always in one of its states, and each state is a type: `Written` or `Archived`.
- **`Decision<Archived>`** is what a method of an aggregate returns: the new state with the events that it raised, or an error.

Look at what is *not* there: `Archived` has no `Rename` and no `Archive`. An archived note cannot be renamed, because there is no method to call.

```mermaid
stateDiagram-v2
    [*] --> Written: Write
    Written --> Written: Rename
    Written --> Archived: Archive / raises NoteArchived
```

## 5. Add a module

A module is one part of an application, with its own database schema. This one has just one. Create `Module.cs`:

[!code-csharp[](~/generated/notes-module.cs)]

Both classes are `partial`, because the generators write the other part: the tables, and the registration of everything in the module.

## 6. Add the use cases

Each use case is a class with a message and a `Handle` method. Create `Features.cs`:

[!code-csharp[](~/generated/notes-features.cs)]

- `WriteNote` creates a note. `Handle` returns the decision, and that is all: **you never save anything yourself**.
- `ArchiveNote` changes one. **`[Load]`** finds the note by the `Id` in the message. It asks for a `Note.Written`, so if the note is already archived the caller gets a 409,
  and `Handle` is not even called.
- `GetNote` reads one. Queries look at the tables directly, through `Reads`.
- `AnnounceArchivedNote` reacts to the event, in the background.
- **`[Public]`** says that anyone may call the endpoint. Leave it out and the project does not compile.

## 7. Wire up the host

Replace what is in `Program.cs`:

[!code-csharp[](~/generated/notes-program.cs)]

`[assembly: RyoikiHost]` generates `AddRyoiki` and `MapRyoiki`. They know every module that the project contains or references.

## 8. Run it

```powershell
dotnet run --urls http://localhost:5000
```

Open a second terminal, and write a note:

```powershell
$note = Invoke-RestMethod http://localhost:5000/notes -Method Post -ContentType application/json -Body '{ "title": "Buy coffee" }'
```

Read it:

```powershell
Invoke-RestMethod "http://localhost:5000/notes/$($note.id)"
```

```text
id                                   state   title
--                                   -----   -----
01a2aabd-d6b2-7a8c-ac40-20dac3a63260 Written Buy coffee
```

Archive it:

```powershell
Invoke-RestMethod "http://localhost:5000/notes/$($note.id)/archive" -Method Post -ContentType application/json
```

The first terminal now says `Buy coffee was archived.` That is the event handler. It ran after the note was saved, and would also have run if the process had been restarted in between.

> [!TIP]
> The request has no body, but PowerShell would still call it a form if you left out `-ContentType`. The endpoint only takes JSON, and would answer with a 415.

Now try to break it. `-SkipHttpErrorCheck` shows the answer instead of an exception:

```powershell
Invoke-RestMethod "http://localhost:5000/notes/$($note.id)/archive" -Method Post -ContentType application/json -SkipHttpErrorCheck
```

```text
title                                                  status code
-----                                                  ------ ----
This is not possible in the current state of the Note.    409 conflict
```

The note is not `Written` any more. The log of the first terminal has the details, which the caller does not get. And without a title:

```powershell
Invoke-RestMethod http://localhost:5000/notes -Method Post -ContentType application/json -Body '{ "title": "" }' -SkipHttpErrorCheck
```

That is a 400 that says what is wrong with `title`. You have written no code for either of them.

## 9. See what was generated

The generated code is not hidden. Let the compiler write it to disk:

```powershell
dotnet build --no-incremental -p:EmitCompilerGeneratedFiles=true
```

It is in `obj/Debug/net11.0/generated/Ryoiki.Generators`. In Visual Studio and Rider you also find it under the analyzers of the project, or with "Go to definition" on `AddRyoiki`.

`Notes.Note.Rows.g.cs` has the table that EF Core maps:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/notes-row.cs)]

And `Notes.ArchiveNote.Handler.g.cs` has what happens when someone archives a note:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/notes-archive.cs)]

Read it from top to bottom: load the note, answer with an error if that fails, call your `Handle`, put the decision into the unit of work, check that nobody has changed the note in the meantime, and
commit. This is the code that you would have written by hand, for every use case.

> [!NOTE]
> Generated code writes `global::Ryoiki.Error` where you would write `Error`, so that nothing in your project can get in its way. This documentation shortens
> such names. [Every generated file](../internals/generated-files.md) also has originals.

## 10. Clean up

Stop the application with <kbd>Ctrl</kbd>+<kbd>C</kbd>, and remove the database:

```powershell
docker rm -f notes-db
```

## What next

- [The big picture](big-picture.md) shows how these parts work together in a larger application.
- The [guide](../guide/decisions.md) explains them one by one, beginning with decisions.
- [The sample shop](../../samples/Shop/README.md) uses nearly every feature, and has a web interface to watch them work.
- [The sample restaurant](../../samples/Restaurant/README.md) never promises a table twice, and shows deadlines, reminders and a waitlist.
