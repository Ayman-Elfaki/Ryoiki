# Gaps

What does a real application need that Ryoiki does not offer? This page compares Ryoiki with a hotel booking system: a modular monolith on
EF Core and ASP.NET Core, with eight modules, some 390 endpoints for staff and customers, and an infrastructure that it wrote itself. Whatever
it had to write, and Ryoiki does not generate, is a gap.

The [comparison with Wolverine](wolverine.md) looks at the features of another library instead.

## What is missing

| The application needs | Ryoiki today |
|---|---|
| **A query that looks into a nested record**, such as the preferred date in the plan of a request | Such a record is one [JSON column](concepts.md#persistence), which queries cannot look into. Flatten what you search for into the state |
| **Cached responses that a commit empties.** The catalog is read all the time and hardly ever changes | Nothing links a query to the aggregates that it reads. An event for every change and `[On(EveryHost = true)]` can empty a cache of your own |
| **Large files from another store**, such as a video in object storage that the viewer can skip through | A feature can answer with a file, but a `Stream` that cannot seek is sent as a whole. Map an endpoint of your own that passes the range on |

## What is possible, but repetitive

| The application needs | Ryoiki today |
|---|---|
| **Two audiences in one module.** Staff and customers each have a prefix, a policy, a scheme for tokens and an OpenAPI document | Each feature says all of that itself. A module can say it, but only for everything in it |
| **A list that searches and shows what belongs to another module**, such as reservations by the phone number of the customer | An interface in the contracts can add names to a page, but not filter it. For that the module keeps a copy of its own, filled by `[On]`. Nothing helps to fill it the first time, or again |
| **Commit, call another system, commit again, and then answer**, for example to create an employee and their account | A job or a [workflow](concepts.md#workflows) does it safely, but the response cannot say how it ended |
| **Settings** with defaults, for everything or for one branch | One aggregate for each group of settings, and a `[Load]` that may be null |
| **Who changed something**, and not only when | `Stamped` has times, and `History` is for workflows. Put the user into the state, or write an audit log with a [behavior](extending.md) |
| **The local time of the business** | Cron jobs have a `TimeZone`. For the rest write a `[Service]` around `TimeProvider` |
| **Migrations of all modules** in one step | The host names each database |

## What is left out on purpose

- **A reaction to another module in the same commit.** A module only commits its own data. Raise an event, and say in a state what is still open.
- **Changes to many rows with one statement.** They go around the decisions of the aggregates.

## What is there

Soft delete, rows that not everyone may see, numbers for documents, search in columns, conflicts between two users, uploads, raw bodies, recurring and
delayed jobs, retries, pages, and errors with data of their own. [Concepts](concepts.md) has them all.

Two things were not looked at: writing the OpenAPI document without starting the host, and asking which policies a user meets.
