---
title: How the generator works
---

# How the generator works

You can use Ryoiki without reading this. It is for those who want to know where the generated code comes from, or who want to change it.

## A part of the compiler

A *source generator* is a program that the C# compiler runs while it compiles your project. It sees the code, and may add files to it. It cannot change anything that you have written. That is why your
classes are `partial`: the generator writes the other part.

Ryoiki uses an *incremental* generator. It also runs in the editor, after each key that you press. So it has to be fast, and it must not do anything twice.

```mermaid
flowchart TB
    subgraph Yours["Your code"]
        S["[Aggregate]<br/>closed partial record Order"]
    end
    subgraph Generator
        direction LR
        F["Find<br/>types with an attribute"] --> P["Parse<br/>into a model"] --> M(["Model<br/>plain data, comparable"]) --> E["Emit<br/>source code"]
    end
    subgraph Added["Added to the compilation"]
        G1["Order.Aggregate.g.cs"]
        G2["Order.Rows.g.cs"]
    end
    S --> F
    E --> G1 & G2
    M -.->|"the same as before?<br/>then stop here"| M
```

1. **Find.** The compiler keeps an index of attributes, and only shows the types that have one of Ryoiki's.
2. **Parse.** The parser asks the compiler about the type: its states, their parameters, the methods that return a `Decision`. The result is a *model*. It holds only text, numbers and lists of them, and
   nothing of the compiler.
3. **Compare.** If the model is the same as before, everything after it is skipped. If you change the body of a method, no model changes, so nothing is written again.
4. **Emit.** The emitter turns the model into C#.

A test in the repository makes an edit that has nothing to do with the models, and checks that nothing is generated again.

## From attribute to file

Each attribute has its own way through the generator:

| Attribute | File | Contains |
|---|---|---|
| `[Id]` | `X.Id.g.cs` | `New`, `From`, comparing, JSON |
| `[Value<T>]` | `X.Value.g.cs` | `Parse` with the rules, JSON |
| `[Event]` | `X.Event.g.cs` | Name, version and key |
| `[Entity]` | `X.Entity.g.cs` | Equality by ID |
| `[Specification]` | `X.Specification.g.cs` | The operators, and the check in memory |
| `[Aggregate]` | `X.Aggregate.g.cs`, `X.Rows.g.cs` | Equality, and the table with both directions of the mapping |
| `[Workflow]` | The same, and `X.Workflow.g.cs` | What to do with each event and each timeout |
| `[Feature]`, `[On]`, `[Job]` | `X.Handler.g.cs` | Load, check, call `Handle`, save, answer |
| The database class | `X.Database.g.cs` | The tables, your configurations of rows, and `Reads` |
| `[Module]` | `X.Module.g.cs` | Registration of everything in the project |
| `[assembly: RyoikiHost]` | `Ryoiki.Host.g.cs` | Registration of every module |

The first ones look at a single type. A module needs to know about all of them, so its file is made at the end:

```mermaid
flowchart TD
    A["Aggregates"] --> DB["Database"]
    C["Configurations of rows"] --> DB
    A --> MOD["Module"]
    H["Features, handlers, jobs"] --> MOD
    S["Services"] --> MOD
    M["[Module]"] --> MOD
    M --> H2["Handlers<br/>(they need the policies of the module)"]
    H --> H2
    MOD -.->|"in another project,<br/>as an assembly"| HOST["Host"]
```

The host finds the modules in the assemblies that it references. Each has an attribute that says so, `[assembly: ModuleContribution(…)]`, which is generated as well.

## Analyzers

The package also brings *analyzers*. They do not add code. They look at yours, and report what must not be:

| Analyzer | Looks for |
|---|---|
| Domain | Aggregates, states and values that are not what they should be |
| Construction | Code that creates or changes a state from outside |
| Specification | Rules that SQL cannot express |
| Application | Features, handlers and modules that cannot be wired up or are not protected |

Everything that they report is an error, not a warning. [What does not compile](illegal-code.md) has examples, and [Diagnostics](../diagnostics.md) has the list.

## At runtime

The generated code calls a small library, for what is the same for every aggregate and handler:

```mermaid
flowchart TB
    subgraph Yours
        Y["Order, PlaceOrder, …"]
    end
    subgraph Generated
        G["OrderRow, OrderRowMapper,<br/>PlaceOrder.Handler, …"]
    end
    subgraph Library["Ryoiki, Ryoiki.EntityFrameworkCore, Ryoiki.AspNetCore"]
        L["AggregateStore, ModuleDbContext,<br/>LeasedQueue, Inbox, FeatureEndpoints, …"]
    end
    G --> Y
    G --> L
    L --> EF["EF Core"] & AC["ASP.NET Core"]
```

There is a rule for what goes where. What depends on *your* types is generated, because then the compiler checks it, and nothing has to be looked up at runtime. What is the same for everyone is
in the library, where it can be tested and corrected without generating anything again.

## See it in your project

```powershell
dotnet build --no-incremental -p:EmitCompilerGeneratedFiles=true
```

The files are in `obj/Debug/net11.0/generated/Ryoiki.Generators`. You can also set breakpoints in them.

Next: [Every generated file](generated-files.md).
