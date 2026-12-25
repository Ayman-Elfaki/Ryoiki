# Restaurant

Reservations for a small restaurant. The same table must never be promised twice, guests have to confirm or lose it, and whoever is on the
waitlist gets what becomes free.

[Shop](../Shop/README.md) shows nearly every part of Ryoiki. This sample shows what a shop has no use for: time, and things that only exist once.

You need Docker and the .NET SDK from [global.json](../../global.json). From the root of the repository:

```powershell
dotnet run --project samples/Restaurant/Restaurant.AppHost
```

[Aspire](https://aspire.dev) starts PostgreSQL, creates the schemas, furnishes the restaurant, and then starts the API and its web app. Open
<http://localhost:5190>. The database is new at every start. Shop uses other ports, so both can run at once.

## What to try

The clock in Operations can be moved, so an evening takes a minute.

1. **Take the last table.** Tomorrow at 19:00 only the corner is free. In Book, choose tomorrow and three people, and reserve 19:00 as Alice.
   Do not confirm.
2. **Wait for it.** Switch to Bob at the top. 19:00 is full, so join the waitlist from 19:00 until 19:00.
3. **Let time pass.** In Operations, press *+16 minutes*. Alice has lost the table, and My visits of Bob has an offer and a message. Confirm it.
4. **Move it.** Under Details, move the visit to another time. What the restaurant waits for starts again, and so does the reminder.
5. **Close a table.** Switch to Sam, who is staff. In Floor, choose tomorrow and close Window 1. Whoever was promised it gets another table.
   If there is none it is tried again for a while. Then the guest gets an apology, and Operations shows the job as dead work.
6. **Run the evening.** Press *To 18:45* until it is tomorrow. In Floor, seat someone, and try to seat a walk-in at a table that is promised.
   Then press *To 19:16*: whoever is not there has lost the table. After three times they cannot reserve any more, until Sam forgives them.

## Never twice

Most rules are about one aggregate, and its version protects them. This one is about two reservations that know nothing of each other, so
only the database can keep it:

```sql
EXCLUDE USING gist ("table" WITH =, tstzrange(starts_at, ends_at) WITH &&)
WHERE (state IN ('Held', 'Confirmed', 'Seated'))
```

EF Core has no word for this, so it is written by hand in [a migration](Restaurant.Host/Migrations/Reservations/20261225020831_NoOverlaps.cs).
The code still looks for a free table first, to give a good answer. If two guests are equally fast, both see the same one, and the
constraint refuses the second commit. `BookTable` has `RetryOnConflict = 3`, so it starts over and finds the next table. The guest only hears
of it if there is none.

For that the constraint must *not* have a name in `HasConflict`. A conflict with a code of its own is an answer for the caller, and Ryoiki does
not start over. The other constraint has one: only one party can sit at a table, and `table.occupied` tells the staff that the guests before
have not left yet. [`ReservationConfiguration`](Restaurant.Reservations/Persistence.cs) explains both.

A walk-in is a reservation that begins as seated. So the same constraint protects guests who have reserved from those who have not.

## Where to look

| What | Example |
|---|---|
| A rule about two aggregates, kept by the database | `NoOverlaps`, and `BookTable` in [Reservations](Restaurant.Reservations/Features/Reservations.cs) |
| A class for the indexes of each table, `IEntityTypeConfiguration` | [Persistence](Restaurant.Reservations/Persistence.cs). Nobody has to register them |
| A deadline that is part of the state, `[On(At = …)]` | `Attendance` in [Background](Restaurant.Reservations/Background.cs) |
| A deadline that loses a race, `[OnError(…, Reaction.Skip)]` | `LapseHold` and `MissVisit` in [Background](Restaurant.Reservations/Background.cs): the guest was faster, so there is nothing to do |
| A deadline that gets more time | `GuestKeptWaiting` in [Background](Restaurant.Reservations/Background.cs): others are still at the table, so nobody is missed yet |
| A deadline that holds even if the worker is late | `Held.Confirm` in [`Reservation`](Restaurant.Reservations/Domain/Reservation.cs) looks at the time itself |
| A job that is queued again when its reason changes, `Unique = true` | `RemindGuest` in [Background](Restaurant.Reservations/Background.cs) |
| A job that goes on until nothing is left to do | `OfferTables` in [Background](Restaurant.Reservations/Background.cs) queues itself for the next guest |
| Two aggregates in one commit | `OfferTables`: the place on the list becomes an offer, and the table is held |
| A state that ends in another module | `ClearClosedTable` and `CheckAssignedTable` in [Background](Restaurant.Reservations/Background.cs): a table is closed while someone reserves it |
| Giving up as something that happens, `GaveUp` | `FindAnotherTable` in [Background](Restaurant.Reservations/Background.cs), heard by the [guests](Restaurant.Guests/Background.cs) |
| `[Load(IfMatch = …)]` and `[ETag]` | `MoveReservation` and `GetReservation` in [Reservations](Restaurant.Reservations/Features/Reservations.cs) |
| `Change<T>` in a `PATCH` | `EditProfile` in [Guests](Restaurant.Guests/Features/Guests.cs) |
| One policy for several states | `OwnsReservation` in [Reservations](Restaurant.Reservations/Features/Reservations.cs) |
| An evening in a test | [EveningTests](../../tests/Restaurant.Tests/EveningTests.cs), and two guests who are equally fast in [ReservationTests](../../tests/Restaurant.Tests/ReservationTests.cs) |

## Projects

| Project | What it is |
|---|---|
| [Restaurant.Reservations](Restaurant.Reservations) | Reservations, walk-ins and the waitlist |
| [Restaurant.Floor](Restaurant.Floor), [Restaurant.Guests](Restaurant.Guests) | Tables, and the guests with their messages. Each module has its own schema |
| `*.Contracts` | What modules may know about each other: IDs, values, events and questions |
| [Restaurant.Host](Restaurant.Host/Program.cs) | The only application with the modules in it. `migrate` as its argument prepares the database and ends |
| [Restaurant.AppHost](Restaurant.AppHost/AppHost.cs) | Starts everything, with Aspire |
| [Restaurant.ServiceDefaults](Restaurant.ServiceDefaults/ServiceDefaults.cs) | OpenTelemetry and health checks, shared by the host and the web app |
| [Restaurant.Web](Restaurant.Web/Program.cs) | The interface: Blazor with [Blazor Blueprint](https://blazorblueprintui.com) |

## What it leaves out

- All times are UTC. A real restaurant has a time zone, but this repository builds with `InvariantGlobalization`, and then Windows does not know
  names such as `Europe/Berlin`.
- Every visit takes two hours and begins on the half hour. The opening hours are in the configuration, under `Restaurant:Hours`.
- Messages are rows on a page. A handler that sends real mail can run twice, see [Events](../../docs/concepts.md#events).
- The host believes whatever the headers `X-User` (a GUID) and `X-Role` (`staff`) say. In development it also maps `/demo/*`, which shows and
  changes everything without asking who is there.
