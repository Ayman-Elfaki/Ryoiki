# Ryoiki and Wolverine

[Wolverine](https://github.com/JasperFx/wolverine) is a messaging platform with many brokers and stores. Ryoiki is a DSL for modular
monoliths on EF Core and ASP.NET Core. Where the two overlap, Ryoiki should do what Wolverine does and prove it with the same
scenarios. This page compares it with Wolverine 7.4, page by page of its documentation.

In the last column, a name in code is a test class of this repository.

## Handlers

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Discovery, naming, one handler per message | `CoreTests` | `[Feature]`, `[On]`, `[Job]`, found by the compiler | `GeneratorTests`, `IllegalCodeTests` |
| Cascading messages, return values | `CoreTests/Acceptance` | Decisions raise events; jobs are enqueued | `MessagingTests` |
| Side effects, storage operations | `StorageActionCompliance` | A handler returns a `Decision`, the only thing that can change an aggregate | `PersistenceTests` |
| Loading entities (`[Entity]`) | `using_storage_return_types_and_entity_attributes` | `[Load]`, specifications | `HttpTests`, `PersistenceTests` |
| `Validate` before a handler | `simple_validation_handlers` | `Validate`, `[Value]` | `HttpTests`, `DataTests`. Asynchronous and with services: `SurroundingsTests` |
| Fluent Validation, data annotations | `fluent_validation_middleware` | None | `Validate` and `[Value]` are checked by the compiler, and one rule belongs in one place |
| Middleware | `middleware_usage` | `[Behavior]` on features, event handlers, jobs and workflows | `HttpTests`, `SurroundingsTests` |
| Error handling: retry, discard, dead letter, pause, per exception | `ErrorHandling/*` | `[OnError<T>(Reaction.…)]`, by exception or error code, and for the whole host; `Jitter`, `Breaker`. Without a rule everything is retried with a growing delay, then given up | `FailureTests`, `MessagingTests` |
| Timeout of one handler | `CoreTests` | `[Job(Timeout = …)]`, or the lease of a queue | `BatchTests`, `QueueTests` |
| Batches | `batch_processing`, `batch_item_isolation` | `[Job(Batch = …)]`. If one fails, each runs alone | `BatchTests` |
| Rate limits | `RateLimitStoreCompliance` | `Limit` of a queue or of all events, shared by all hosts | `BatchTests` |
| Sticky handlers | `sticky_message_handlers` | None | Binds a handler to the endpoint of a broker. Here every handler has its own progress |
| Several tenants, rows apart | `ConjoinedTenancyCompliance` | Query filters over a scoped service | `ScopeTests`. A database per tenant is not covered |

## Messaging

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Publish and subscribe | `TransportCompliance` | Events, delivered through an outbox; `IEventTransport` can be replaced | `MessagingTests` |
| Invoke, request and reply | `remote_invocation` | Inject the `Handler` of a feature | `BoardTests`. Everything is in one process, so there is nothing to reply to |
| Message names and versions | `CoreTests` | `[Event("name", Version = 2)]`; the name does not follow the type | `CoreTests`, `MessagingTests` |
| Unknown messages | `UnknownStoredMessageTypesCompliance` | Retried, because a newer host may know them, then kept as dead | `MessagingTests` |
| Scheduled messages | `ScheduledJobCompliance` | Jobs with a due time | `MessagingTests` |
| Cancel and reschedule | `ScheduledMessageCancellationCompliance` | `[Job(Key = …)]` with `Cancel` and `Reschedule`, in the transaction of the decision | `SchedulingTests` |
| Expiration | `discarding_expired_envelopes` | `[Job(ExpiresAfter = …)]`. Not for events, which must not get lost | `SchedulingTests` |
| Recurring messages | `RecurringMessageCompliance` | `[Job(Cron = …, TimeZone = …)]`, `[Job(Every = …)]`, `ISchedules` to pause, resume and trigger | `MessagingTests`, `CronTests`, `ScheduleTests` |
| Order within a group | `DurablePartitionedSlotExpansionCompliance` | `Key` of a job or event, on all hosts and also across retries | `OrderTests` |
| Headers, correlation, user name | `correlation_id_from_request_through_to_message_context` | The trace, `IWorkContext` | `MessagingTests`, `SurroundingsTests`, `ContextTests` |
| Transports, listeners, subscriptions, routing, sending failures, claim checks, encryption, interop, global partitioning, broadcast | `TransportCompliance` | None | Brokers are not covered. Everything runs in one process on one database |

## Durability

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Outbox and inbox | `MessageStoreCompliance`, `end_to_end_efcore_persistence` | In the database of the module, in the same commit | `MessagingTests`, `DurabilityTests` |
| Recovery after a crash | `DurabilityPassRecoveryCompliance`, `RecoverableIncomingCompliance` | Leases that expire | `MessagingTests`, `DurabilityTests` |
| A burst that is larger than one batch | `durable_local_queue_saturation` | Batches until nothing is due | `DurabilityTests` |
| A commit that was applied but reported an error | `Bug_5410…` | The event is handled once, and a feature does not report a conflict with itself | `DurabilityTests` |
| A dead letter that cannot be written | `DeadLetterMoveAtomicityCompliance` | Stays leased, and is given up after that without running again | `DurabilityTests` |
| Failures while the store is away | `InboxOutageMessageStore` | Workers try again; a host still stops | `DurabilityTests` |
| Chaos | `DurabilityChaosRig` | Connections are cut while two hosts work | `DurabilityTests` |
| Duplicates of one message | `efcore_eager_idempotency_rides_the_handler_transaction` | The inbox | `MessagingTests`, `DurabilityTests` |
| Duplicates of one intention | `DeduplicationStoreCompliance` | `[Job(Unique = true)]`, `[Job(UniqueFor = …)]` | `SchedulingTests`. For requests see [HTTP](#http) |
| Dead letters: list, replay, discard, groups | `DeadLetterAdminCompliance`, `DeadLetterFailureGroupCompliance` | `IDeadWork` and `MapRyoikiOperations`: list, group, retry, correct, discard. `KeepDead` | `DeadWorkTests`, `OperationsTests` |
| `Fault<T>` when a message is given up | `DurableFaultPublishingCompliance` | `GaveUp` returns an event, saved together with the end of the work | `FailureTests`, `DurabilityTests` |
| Leaders, nodes, agents | `LeadershipElectionCompliance`, `NodePersistenceCompliance` | None | Leases need no leader |
| Actors | `ActorTests` | None | A workflow with order per key does the same work without a place in memory |

### EF Core

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Transactional middleware | `transaction_middleware_mode_tests` | Every handler that returns a decision commits once | `PersistenceTests` |
| Optimistic concurrency | `Optimistic_concurrency_with_ef_core` | Every aggregate has a version; what was loaded is checked too | `PersistenceTests`, `HttpTests` |
| Domain events | `lightweight_domain_events_are_atomic_5262` | A decision holds its events | `MessagingTests` |
| Query plans | `batch_query_tests` | `[Specification]`, also in memory | `PersistenceTests`, `ValueQueryTests` |
| Several queries in one round trip | `batch_query_tests` | None | Needs SQL for one provider at a time |
| Migrations | | Those of EF Core | `Shop` |
| Marten, Polecat, Fisher, event sourcing | `MartenTests` | None | Event sourcing is not covered |

### Workflows

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Sagas | `GuidIdentifiedSagaComplianceSpecs`, `RevisionedSagaCompliance` | `[Workflow]` | `MessagingTests`, `DeadlineTests` |
| Timeouts, replaced and cancelled ones | `SagaTimeoutCancellationCompliance` | `[On(After = …)]`, `[On(At = …)]`. Only the latest one of a state counts | `DeadlineTests`, `MessagingTests` |
| A saga that is not found, late messages | `saga_not_found_usages` | Too early is retried and too late is given up, or `[On(IfMissing = …, IfLate = …)]` ignores them | `MessagingTests`, `WorkflowTests` |
| Compensation | `SagaCompensationCompliance` | States and transitions, and `[On]` for the event of a step that was given up (`GaveUp`) | `FailureTests`, `CatalogTests`. There is no undo stack: the state says what has to be undone |
| History, retention | `SagaHistoryCompliance`, `SagaRetentionCompliance` | `[Workflow(History = true, KeepEnded = …)]` | `WorkflowTests`. Steps are in a table of the workflow, not in one for all |
| Counting and finding sagas | `SagaCountCompliance`, `SagaIdleDiagnosticsCompliance` | Queries over `Reads` | `ValueQueryTests` |
| Parents and children | `SagaChildrenCompliance` | None | Events with the ID of the other workflow, as between any two modules |
| Fan-in | `fan_in_actor_5666` | A `Key` on the events, or conflicts are retried | `OrderTests` |
| Changing sagas that are running | | Names of events and jobs do not follow types | `DeadlineTests` |
| Drawing the flow of a saga | `drawing_saga_flows_5670` | None | The states and what leads from one to the next are types |

## HTTP

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Endpoints, routing, JSON | `posting_json`, `end_to_end` | `[Feature(Verb.Post, "/orders")]` | `HttpTests` |
| Query strings, `[AsParameters]` | `strict_query_string_binding` | The message, always strict | `DataTests` |
| Validation, problem details | `problem_details_usage_in_http_middleware` | `Error`, `IErrorMapper` | `HttpTests`, `DataTests` |
| Exceptions | `OnExceptionTests` | `Error`, and the exception handler of ASP.NET Core | `HttpTests`. Trying again after a conflict: `[RetryOnConflict]`, `FailureTests` |
| Authorization | `authorize_method_convention_6582` | `[Require<TPolicy>]`, and `[Authorize]` on top of it | `HttpTests`, `EndpointTests` |
| Rate limiting | `RateLimitingTests` | `[EnableRateLimiting]`, `[DisableRateLimiting]` | `EndpointTests` |
| Output caching | `OutputCacheTests` | `[OutputCache]` | `EndpointTests` |
| Response caching | `response_cache` | `[ResponseCache]` | `EndpointTests` |
| Metadata, OpenAPI | `open_api_generation` | Generated; attributes of ASP.NET Core replace it | `EndpointTests`, `DataTests` |
| Paging | `paging_6281` | `ToPage` with a cursor | `PagingTests` |
| Idempotency keys | `logical_deduplication_on_http_endpoints` | `[Idempotent]`. A repeated request gets the first answer, where Wolverine refuses it with a 409 or an empty success | `IdempotencyTests` |
| Conditional requests | `conditional_requests_6273` | `[ETag]`, `[IfMatch]` with `[Load(Version = …)]`. A missing `If-Match` that is required is a 400, not a 428. A response after a write has no new `ETag` | `PreconditionTests`, `ThemeTests`, `CatalogTests` |
| Only validating | `validate_only_requests_6283` | `[ValidateOnly]`, for each feature. There is no switch for all, because behaviors do not run | `PreconditionTests` |
| Headers, cookies, forms, files, raw bodies | `header_binding`, `strict_header_binding`, `binding_gaps_6276`, `using_form_parameters` | `[Header]`, `[Cookie]`, `[Form]`, `IFormFile`, `[RawBody]`. What cannot be read is always a 400, never left out | `RequestShapeTests` |
| Claims as parameters | `binding_gaps_6276` | `ICurrentUser` | `EndpointTests` |
| Streaming | `streaming_handler_support`, `server_sent_events_keep_alive_6548` | `[Streamed]`, as JSON lines or server-sent events | `ResponseShapeTests` |
| Status codes, `Location`, long operations | `using_create_response…`, `operation_status_saga_storage_6284` | `Created<T>`, `Accepted<T>`. The status of a long operation is a feature that reads its workflow, and `KeepEnded` deletes that | `ResponseShapeTests`, `WorkflowTests` |
| Merge patch | `patch_requests_6277` | `Change<T>`, for each property. JSON Patch (RFC 6902) is not supported | `RequestShapeTests` |
| Content negotiation, versions of an API | `ContentNegotiationTests` | None | JSON only. A version is a route of its own |
| Policies over all endpoints | `using_policies_and_attributes…` | Attributes on the module, or on the route group of the host | `EndpointTests` |
| Generated clients, NSwag | | The OpenAPI document | `DataTests` |

## Running and testing

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| Traces, metrics | `executing_activity_spans_async_handler` | `Telemetry`, `[Traced]` for audited members | `MessagingTests`, `DeadWorkTests`, `SurroundingsTests` |
| Health checks | `Wolverine.HealthChecks.Tests` | `AddHealthChecks().AddRyoiki()` | `MessagingTests`, `QueueTests` |
| Application clock | `scheduling_reads_the_application_clock_6174` | `TimeProvider` everywhere | `MessagingTests` |
| Graceful shutdown | `buffered_local_queue_shutdown_waits_for_in_flight_5254` | Work is ended or given back | `MessagingTests`, `QueueTests`, `DurabilityTests` |
| Tracked sessions, letting time pass, stubs | `Wolverine.Tracking` | `Track`, `RunUntil`, `ReplaceHandler`, `ReplaceJob`, `ClearWork` | `TrackingTests` |
| Analyzers | `wolv0001` to `wolv0004` | RYK001 to RYK014 | `IllegalCodeTests` |
| Run-time code generation, diagnostics on the command line, extensions | `CoreTests` | None | The code is generated by the compiler and can be read in the editor |
| gRPC, SignalR, AI, F#, Bobcat, Native AOT, serverless | | None | Outside of what Ryoiki is for |
