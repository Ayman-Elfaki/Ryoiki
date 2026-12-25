# Shop

A small shop for coffee and tea that uses nearly every part of Ryoiki, with a web interface to watch it work.

You need Docker and the .NET SDK from [global.json](../../global.json). From the root of the repository:

```powershell
dotnet run --project samples/Shop/Shop.AppHost
```

[Aspire](https://aspire.dev) starts PostgreSQL, creates the schemas, lists the first products, and then starts the shop
and its web app. Open <http://localhost:5090>. The console also prints a link to the Aspire dashboard, which has the logs,
traces and metrics. If your browser does not trust the dashboard, run `dotnet dev-certs https --trust` once.

The database is new at every start.

## What to try

1. **Buy something.** In the Store, add a product and place the order. The stock goes down a moment later, because the
   catalog hears about it through an event. Pay on the page of the order and its workflow completes.
2. **Be someone else.** Switch users at the top. Alice and Bob are customers, Sam is staff, and Mia is a manager. In the
   Catalog, change a price as Sam: open drafts follow, placed orders keep theirs.
3. **Break something.** Pay too little. The event is refused, tried again, and after about 20 seconds it is dead work in
   Operations. Switch to Sam to correct the amount and try it again.
4. **Wait three days.** Leave an order unpaid and move the clock in Operations. The order is cancelled and its units are
   for sale again.
5. **Run the Lab.** It sends real requests and compares the answers with what the documentation promises.

## Projects

| Project | What it is |
|---|---|
| [Shop.AppHost](Shop.AppHost/AppHost.cs) | Starts everything, with Aspire |
| [Shop.ServiceDefaults](Shop.ServiceDefaults/ServiceDefaults.cs) | OpenTelemetry and health checks, shared by the host and the web app |
| [Shop.Web](Shop.Web/Program.cs) | The interface: Blazor with [Blazor Blueprint](https://blazorblueprintui.com). Knows the shop by its HTTP API and the contracts |
| [Shop.Host](Shop.Host/Program.cs) | The only application with the modules in it. `migrate` as its argument prepares the database and ends |
| [Shop.Orders](Shop.Orders), [Shop.Catalog](Shop.Catalog), [Shop.Billing](Shop.Billing) | The modules, each with its own schema |
| `*.Contracts` | What modules may know about each other: IDs, values, events and questions |
| [Shop.Auditing](Shop.Auditing/Auditing.cs) | A plugin |

## Where each feature is

### Domain

| Feature | Example | See it in |
|---|---|---|
| `[Id]` | `OrderId`, `ProductId` in the [contracts](Shop.Orders.Contracts/Orders.cs) | Everywhere |
| `[Value<T>]` with bounds and a pattern | `Quantity`, `Sku` in the [contracts](Shop.Orders.Contracts/Orders.cs) | Lab, "Every mistake at once" |
| `Normalize`, `Check` | `Sku`, `Money` in the [contracts](Shop.Orders.Contracts/Orders.cs) | Lab, "One SKU, one product" |
| `[Aggregate]` with a type per state | [`Order`](Shop.Orders/Domain/Order.cs), [`Product`](Shop.Catalog/Domain/Product.cs) | Orders |
| `[Entity]`, `EntityList`, `NonEmpty` | `OrderLine` in [`Order`](Shop.Orders/Domain/Order.cs), `Reservation` in [`Product`](Shop.Catalog/Domain/Product.cs) | An order |
| `[Columns]` on a record, and a query that looks into it | `Address` in [`Order`](Shop.Orders/Domain/Order.cs), `ListOrders` in [Orders](Shop.Orders/Features/Orders.cs) | The API: `/orders?city=Berlin` |
| `DomainError` | `OrderErrors`, [`CatalogErrors`](Shop.Catalog/Domain/Product.cs) | Lab, "Rules and states" |
| `Decision.Then` | `Draft.Take` in [`Order`](Shop.Orders/Domain/Order.cs) | Merging drafts |
| `Decision.Raise` | `Draft.Place` in [`Order`](Shop.Orders/Domain/Order.cs) | Operations, events |
| `Decision<Removed<T>>` | `Remove` in [`Product`](Shop.Catalog/Domain/Product.cs) | Catalog, Edit, Remove |
| A transition that can end in two states | `Reserve` in [`Product`](Shop.Catalog/Domain/Product.cs) | Buying the last units |
| `[Specification]`, combined with `&`, `\|`, `!` | [Specifications](Shop.Catalog/Domain/Specifications.cs), `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs) | Store, filters |
| `[Service]`, static, scoped and singleton | `Pricing` in [`Order`](Shop.Orders/Domain/Order.cs), [`OrderLookup`](Shop.Orders/Background.cs), [`ProductCsv`](Shop.Catalog/CatalogModule.cs) | Catalog, CSV |

### Features

| Feature | Example | See it in |
|---|---|---|
| `[Feature]` with every verb | [Products](Shop.Catalog/Features/Products.cs), [Orders](Shop.Orders/Features/Orders.cs) | Everywhere |
| `[Feature]` without a route, called from code | `ImportProduct` in [Products](Shop.Catalog/Features/Products.cs), called in [Database](Shop.Host/Database.cs) | The first products |
| `Validate` | `EditProduct`, [`MergeOrders`](Shop.Orders/Features/Orders.cs) | The API: change nothing, or merge an order with itself |
| `Respond` | `OpenOrder`, and with two states `ChangeOrder` in [Orders](Shop.Orders/Features/Orders.cs) | An order, Change order |
| `Created<T>` | `OpenOrder` in [Orders](Shop.Orders/Features/Orders.cs) | The API: 201 and a `Location` |
| `[Public]` | `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs) | Store, not signed in |
| `[Require<SignedIn>]`, for a whole module | [`OrdersModule`](Shop.Orders/OrdersModule.cs) | Lab, "Strangers" |
| An attribute of ASP.NET Core | `[EndpointSummary]` on `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs) | The OpenAPI document |
| A policy about the user | `Staff` in [Products](Shop.Catalog/Features/Products.cs) | Catalog, as Alice |
| A policy about the message, and two policies at once | `ManagerForLargeAmounts` in [Products](Shop.Catalog/Features/Products.cs) | Lab, "Two policies" |
| A policy about the loaded state, for any message | `OwnsOrder` in [Orders](Shop.Orders/Features/Orders.cs) | Lab, "Strangers" |
| A policy that asks another module | `OwnsPaidOrder` in [Billing](Shop.Billing/Billing.cs) | An order, payments |
| `[Load]` | `PlaceOrder` in [Orders](Shop.Orders/Features/Orders.cs) | Placing an order |
| `[Load(Key = …)]` | `MergeOrders` in [Orders](Shop.Orders/Features/Orders.cs) | Merging drafts |
| `[Load(Version = …)]` | `ChangePrice` in [Products](Shop.Catalog/Features/Products.cs) | Lab, "Two people, one form" |
| A `[Load]` that may be null | `SaveDraft` in [Orders](Shop.Orders/Features/Orders.cs) | Lab, "The same request twice" |
| `[Load<TSpecification>]`, filled by a method or from the message | `AddProduct`, `RemoveLine` in [Orders](Shop.Orders/Features/Orders.cs) | Store, your draft |
| `[Load<TSpecification>(Max = …)]` | `ExpireDrafts` in [Background](Shop.Orders/Background.cs) | Operations, +31 days |
| Several aggregates in one commit | `MergeOrders`, `ChangeOrder` in [Orders](Shop.Orders/Features/Orders.cs) | Lab, "Both or neither" |
| Any number of aggregates in one commit | `ArrangeProducts` in [Products](Shop.Catalog/Features/Products.cs) | Catalog, ↑ |
| Versions and conflicts | Every aggregate | Lab, "Lost race" |
| `[Feature(…, RetryOnConflict = …)]` | `ChangePrice` in [Products](Shop.Catalog/Features/Products.cs) | Lab, "Drafts follow the price" |
| `[Feature(…, Idempotent = true)]` | `ReceivePayment` in [Billing](Shop.Billing/Billing.cs) | Lab, "Paid once" |
| `[Aggregate(Stamped = true)]` | [`Product`](Shop.Catalog/Domain/Product.cs), read by `BrowseProducts` | Catalog, Changed |
| `Reads` for queries | `ListOrders` in [Orders](Shop.Orders/Features/Orders.cs) | Orders |
| `[FeatureGroup]` | `ForStaff` in [Products](Shop.Catalog/Features/Products.cs) | Catalog, as Sam |
| `FileAnswer` | `ExportProducts` in [Products](Shop.Catalog/Features/Products.cs) | Catalog, CSV |
| `[Cached]` | `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs), emptied by whatever changes a product | Store, after an edit in the catalog |
| `ToPage`, `Cursor` | `ListOrders`, and `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs) | Store, Next |
| The `Value` inside a column, in SQL | The totals of `ListOrders`, the search of `BrowseProducts` in [Products](Shop.Catalog/Features/Products.cs) | Orders; Store, Search |

### Between requests

| Feature | Example | See it in |
|---|---|---|
| `[Event]` and `[On]` between modules | `OrderPlaced`, handled in the [catalog](Shop.Catalog/Background.cs) | Lab, "From order to stock" |
| A new version of an event | `OrderPlacedV1` in the [contracts](Shop.Orders.Contracts/Orders.cs) | Lab, "An event from last year" |
| A handler that decides about an aggregate | `CancelUnpaidOrder` in [Background](Shop.Orders/Background.cs) | Lab, "Three days later" |
| `[Job]` queued by a handler | `RepriceDrafts` in [Background](Shop.Orders/Background.cs) | Lab, "Drafts follow the price" |
| `[Job(Key = …)]`, `Cancel`, `Reschedule`, `ExpiresAfter` | `RemindOfDraft` in [Background](Shop.Orders/Background.cs), moved and cancelled by the [features](Shop.Orders/Features/Orders.cs) | Operations, jobs of orders, after placing an order |
| `[Job(Queue = …, Timeout = …)]` | `RepriceDrafts` in [Background](Shop.Orders/Background.cs) | Lab, "Drafts follow the price" |
| `[Job(Batch = …)]`, `workers.Queue(…)` with a `Limit` | `SendReceipt` in [Background](Shop.Orders/Background.cs), [Program](Shop.Host/Program.cs) | Operations, jobs of orders, after placing an order |
| `[Event(Key = …)]`, `workers.Events(…)` | The contracts of the [orders](Shop.Orders.Contracts/Orders.cs) and the [catalog](Shop.Catalog.Contracts/Catalog.cs), [Program](Shop.Host/Program.cs) | Operations, events |
| `[Job(Cron = …)]` | `ExpireDrafts` in [Background](Shop.Orders/Background.cs) | Operations, +31 days |
| `[Job(Every = …)]` | `ReorderStock` in the [catalog](Shop.Catalog/Background.cs) | Decaf beans, one minute after the start |
| `IOperations` | [Program](Shop.Host/Program.cs), `MapRyoikiOperations` | Operations as Sam, pause and run now |
| A list of decisions | `ExpireDrafts`, `ReorderStock` | The same |
| Work that may run twice | `ReserveStock` in the [catalog](Shop.Catalog/Background.cs) | [CatalogTests](../../tests/Ryoiki.Integration.Tests/CatalogTests.cs) |
| `[Workflow]` | `Fulfilment` in [Background](Shop.Orders/Background.cs) | An order, payment workflow |
| `[On(After = …)]` | `GiveUp` in `Fulfilment` | Lab, "Three days later" |
| `[On(At = …)]` | `Remind` in `Fulfilment` | Lab, "Two days later" |
| `[On(Key = …)]` | `Replace` in `Fulfilment` | An order, Change order |
| `[On(IfMissing = …, IfLate = …)]` | `Pay` and `Replace` in `Fulfilment` | |
| `[Workflow(History = true, KeepEnded = …)]` | `Fulfilment`, read by `GetOrder` in [Orders](Shop.Orders/Features/Orders.cs) | An order, payment workflow. One that nobody pays: Operations, +3 days, and after +31 days it is gone |
| `[OnError]`, `GaveUp` | `ReserveStock` in the [catalog](Shop.Catalog/Background.cs), heard by `ReportFailedReservation` in [Background](Shop.Orders/Background.cs) | [CatalogTests](../../tests/Ryoiki.Integration.Tests/CatalogTests.cs) |
| Retries and dead work | [Program](Shop.Host/Program.cs), `MapRyoikiOperations` | Lab, "Paid too little", then Operations as Sam |

### Modules, host and extensions

| Feature | Example | See it in |
|---|---|---|
| `[Module]`, contracts and lookups | [`ICatalogLookup`](Shop.Catalog.Contracts/Catalog.cs), [`IOrderLookup`](Shop.Orders.Contracts/Orders.cs) | Store, adding a product |
| `OnConfigureServices` | [`CatalogModule`](Shop.Catalog/CatalogModule.cs) | Decaf beans, one minute after the start |
| `OnRowsConfigured`, `HasConflict` | [`CatalogDb`](Shop.Catalog/CatalogModule.cs), [`OrdersDb`](Shop.Orders/OrdersModule.cs) | Lab, "One SKU, one product" |
| `[Behavior]` on a feature and on a module, also around its background work, `IWorkContext` | [`AuditedAttribute`](Shop.Auditing/Auditing.cs) | Catalog, audit log, as Sam |
| `[ModuleContribution]`, services and endpoints | [`AuditingContribution`](Shop.Auditing/Auditing.cs) | Catalog, audit log, as Sam |
| `[RyoikiHost]`, `AddRyoiki`, `MapRyoiki` | [Program](Shop.Host/Program.cs) | |
| `ConfigureWorkers` | [Program](Shop.Host/Program.cs) | Operations |
| A replaced `IErrorMapper` | [`TracedErrorMapper`](Shop.Host/Observability.cs) | Lab, any refusal: `traceId` |
| A replaced `IEventTransport` | [`RecordingTransport`](Shop.Host/Demo/DemoServices.cs) | Operations, events |
| A replaced `TimeProvider` | [`DemoClock`](Shop.Host/Demo/DemoServices.cs) | Operations, clock |
| Traces and metrics | [Program](Shop.Host/Program.cs) | Aspire dashboard. One trace runs from the web app to the last job |
| `[Traced]` | `PlaceOrder`, `OrderPlaced`, `SendReceipt` | Aspire dashboard: `ryoiki.message.id`, `order_id` and `order` |
| Health check | [Program](Shop.Host/Program.cs) | Operations: degraded while there is dead work |
| OpenAPI, with a document for the endpoints of staff | [Program](Shop.Host/Program.cs) | <http://localhost:5080/openapi/v1.json>, <http://localhost:5080/openapi/staff.json> |
| `Ryoiki.Testing` | [CatalogTests](../../tests/Ryoiki.Integration.Tests/CatalogTests.cs) | `RunDueWork`, `ShouldBeAccepted`, `ShouldBeRejected`; more in [Testing](../../docs/testing.md) |

### Not shown

- Replacing `ICurrentUser`, `IJobScheduler` or `IAggregateStore`. It works like the replacements above.
- An event handler that returns a tuple. It works like `MergeOrders`.
- A `Validate` that asks a service. See [Concepts](../../docs/concepts.md#features).
- The analyzers, because code they reject does not compile. See [Diagnostics](../../docs/diagnostics.md).

## Not for production

The host believes whatever the headers `X-User` (a GUID) and `X-Role` (`staff`, `manager`) say. In development it also maps
`/demo/*`, which shows and changes everything without asking who is there.
