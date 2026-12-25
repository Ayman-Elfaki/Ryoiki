# Ryoiki and Wolverine

[Wolverine](https://github.com/JasperFx/wolverine) is a messaging platform with many brokers and stores. Ryoiki is a DSL for modular
monoliths on EF Core and ASP.NET Core. Where the two overlap, Ryoiki should do what Wolverine does and prove it with the same
scenarios. This page compares it with Wolverine 7.4.3, page by page of its documentation, and says why something is missing. Its
introductions, migration guides and general tutorials have no row, because they repeat what other pages say.

Each name in the first column leads to a page of Wolverine. In the last column, a name in code is a test class of this repository.

- [Coming from Wolverine](#coming-from-wolverine)
- [Handlers](#handlers), [Messaging](#messaging), [Durability](#durability), [EF Core](#ef-core), [Workflows](#workflows), [HTTP](#http),
  [Running and testing](#running-and-testing)
- [What is not covered](#what-is-not-covered)

## Coming from Wolverine

| Wolverine | Ryoiki |
|---|---|
| A message handler | `[Feature]` for a request, `[On]` for an event, `[Job]` for work in the background |
| `PublishAsync`, a cascading message, `OutgoingMessages` | `Raise` on a decision, which saves the event with it |
| `ScheduleAsync`, a message to a local queue | `SendReceipt.Enqueue(jobs, args, due)`, with a `Queue` on the job |
| `InvokeAsync<T>` | The generated `Handler` of a feature |
| `[Entity]`, `IStorageAction<T>` | `[Load]`, and the `Decision` that `Handle` returns |
| `HandlerContinuation.Stop`, `ProblemDetails` | Return an `Error`. Nothing is saved then, and HTTP answers with its status |
| Middleware, policies | `[Behavior]` on a handler or a module, `ConfigureWorkers` for the host |
| `OnException<T>()` with `MoveToErrorQueue`, `Discard` or a pause | `[OnError<T>]` with `Reaction.GiveUp`, `Skip` or `Pause` |
| `Fault<T>` | `GaveUp`, next to `Handle` |
| A dead letter | Dead work, in the same table as before |
| `GroupId` and partitioning | `Key` of an event or a job |
| Headers of an envelope | `IWorkContext` |
| `Saga`, `MarkCompleted` | `[Workflow]`, and a state that nothing leads out of |
| `TimeoutMessage`, a static `NotFound` | `[On(After = …)]`, `[On(IfMissing = …)]` |
| `[DeduplicatedWithResponse]`, `[Deduplicated]` | `[Feature(…, Idempotent = true)]` for a request, `UniqueFor` for a job |
| `CreationResponse`, `AcceptResponse` | `Created<T>`, `Accepted<T>` |
| `TrackActivity()`, `PlayScheduledMessagesAsync` | `Track`, `RunUntil` |

What is different although it looks the same:

- **A handler does not save.** It returns a decision, and the commit follows. There is no `SaveChangesAsync` to call or to forget.
- **`next()` of a behavior includes the commit.** What comes after it is Wolverine's `AfterCommit`, not its `After`.
- **What fails is tried again**, up to 16 times in all within about 45 minutes, unless a rule says otherwise. In Wolverine it is a dead letter
  at once, unless a rule says that it is tried again.
- **A module handles one event at a time on each host**, in the order in which they were raised, where a local queue of Wolverine is parallel.
  Give the events a [`Key`](concepts.md#events) before you raise the `Parallelism`.
- **There is nothing to route.** An event reaches every handler of every module, and a job has exactly one.
- **Mistakes in how things are wired do not compile**, where Wolverine reports most of them when the host starts.

## Handlers

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Discovery][w-handlers-discovery], [handlers][w-handlers] | `CoreTests` | `[Feature]`, `[On]`, `[Job]`, found by the compiler | `GeneratorTests`, `IllegalCodeTests` |
| [Several handlers of one message][w-handlers], [sticky ones][w-handlers-sticky] | `Bug_2004_separated_handler_stuff`, `sticky_message_handlers` | Any number of `[On]`, in any module. Each has its own transaction, rules and progress | `MessagingTests`, `FailureTests`. Nothing to be sticky to: there are no endpoints |
| [Cascading messages][w-handlers-cascading], [return values][w-handlers-return-values] | `CoreTests/Acceptance` | Decisions raise events; jobs are enqueued | `MessagingTests` |
| [Side effects][w-handlers-side-effects] | `StorageActionCompliance` | A handler returns a `Decision`, the only thing that can change an aggregate. `AllOrNothing` for many | `PersistenceTests`, `SlideTests` |
| [Loading entities][w-handlers-persistence] | `using_storage_return_types_and_entity_attributes` | `[Load]`, specifications | `HttpTests`, `PersistenceTests`, `ThemeTests` |
| `Validate` [before a handler][w-handlers], [railway programming][w-tutorials-railway-programming] | `simple_validation_handlers` | `Validate`, `[Value]`, `Result` | `HttpTests`, `DataTests`, `CoreTests`. Asynchronous and with services: `SurroundingsTests` |
| [Fluent Validation][w-handlers-fluent-validation], [data annotations][w-handlers-dataannotations-validation] | `fluent_validation_middleware` | None | `Validate` and `[Value]` are checked by the compiler, and one rule belongs in one place |
| [Middleware][w-handlers-middleware] ([tutorial][w-tutorials-middleware]) | `middleware_usage` | `[Behavior]` on features, event handlers, jobs and workflows | `HttpTests`, `SurroundingsTests` |
| [After a commit that failed][w-http-exception-handling] | `on_commit_failed` | The result of `next()` in a behavior | `SurroundingsTests` |
| [Error handling][w-handlers-error-handling], [resiliency][w-tutorials-resiliency] | `ErrorHandling/*` | `[OnError<T>(Reaction.…)]`, by exception or error code, and for the whole host; `Jitter`, `Breaker` | `FailureTests`, `MessagingTests` |
| [Timeout][w-handlers-timeout] | `CoreTests` | `[Job(Timeout = …)]`, or the lease of a queue | `BatchTests`, `MessagingTests` |
| [Batches][w-handlers-batching] | `batch_processing`, `batch_item_isolation` | `[Job(Batch = …)]`. If one fails, each runs alone. Not for events | `BatchTests` |
| [Rate limits][w-handlers-rate-limiting] | `RateLimitStoreCompliance` | `Limit` of a queue or of all events, shared by all hosts | `BatchTests` |
| [Tenants][w-handlers-multi-tenancy], rows apart | `ConjoinedTenancyCompliance` | Query filters over a scoped service | `ScopeTests` |
| [Tenants][w-tutorials-multi-tenancy], a database for each | `EfCoreTests.MultiTenancy` | None | [Not covered](#what-is-not-covered) |
| [Modular monoliths][w-tutorials-modular-monolith] | `EcommerceModularMonolithSpec` | `[Module]`. Another module can only be reached through its contracts | `IllegalCodeTests`, `GeneratorTests` |

## Messaging

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Publish and subscribe][w-messaging-message-bus], [local queues][w-messaging-transports-local] | `TransportCompliance` | Events, delivered through an outbox, and jobs in named queues. `IEventTransport` can be replaced | `MessagingTests`, `QueueTests` |
| [Invoke][w-messaging-message-bus], request and reply, [a mediator][w-tutorials-mediator] | `remote_invocation` | Inject the `Handler` of a feature | `BoardTests`. All modules are in one process, so there is nothing to reply to |
| [Names and versions of messages][w-messages] | `CoreTests` | `[Event("name", Version = 2)]`; the name does not follow the type | `CatalogTests`, `MessagingTests` |
| [Serializers][w-messages] | `Wolverine.MessagePack.Tests` | None | Only the module itself reads it, and in JSON dead work can be read and corrected |
| [Unknown messages][w-messaging-unknown] | `UnknownStoredMessageTypesCompliance` | Retried, because a newer host may know them, then kept as dead | `MessagingTests` |
| [Scheduled messages][w-messaging-message-bus] | `ScheduledJobCompliance` | Jobs with a due time | `SchedulingTests` |
| [Cancel and reschedule][w-messaging-scheduled-cancellation] | `ScheduledMessageCancellationCompliance` | `[Job(Key = …)]` with `Cancel` and `Reschedule`, in the transaction of the decision | `SchedulingTests` |
| [Expiration][w-messaging-expiration] | `discarding_expired_envelopes` | `[Job(ExpiresAfter = …)]`. Not for events, which must not get lost | `SchedulingTests` |
| [Recurring messages][w-messaging-recurring] | `RecurringMessageCompliance`, `recurring_every_second_and_skip_while_running` | `[Job(Cron = …, TimeZone = …)]`, `[Job(Every = …)]`, `IOperations` to pause, resume and trigger. Runs never overlap | `MessagingTests`, `CronTests`, `ScheduleTests` |
| [Order within a group][w-messaging-partitioning] | `DurablePartitionedSlotExpansionCompliance` | `Key` of a job or event, on all hosts and also across retries | `OrderTests` |
| [Work for one host at a time][w-messaging-exclusive-node-processing] | `exclusive_listeners` | `Key`, or the one lane that events and queues have on each host | `OrderTests`, `MessagingTests` |
| [Headers][w-messaging-header-propagation], correlation, user name | `correlation_id_from_request_through_to_message_context` | The trace, `IWorkContext` | `MessagingTests`, `SurroundingsTests`, `ContextTests` |
| [Broadcast to all nodes][w-messaging-broadcast-to-all-nodes] | `broadcast_to_all_nodes` | `[On(EveryHost = true)]`. Every host reads the outbox for itself | `EveryHostTests` |
| [Messages from a table of another system][w-messaging-transports-external-tables] | `external_table_polling_lock` | None | A recurring job that loads what is new does the same |
| [Listeners][w-messaging-listeners], [subscriptions][w-messaging-subscriptions], [routing][w-messaging-policies], [topics][w-messaging-broadcast-to-topic], [endpoints][w-messaging-endpoint-operations], [sending failures][w-messaging-sending-error-handling] | `TransportCompliance` | None | They belong to brokers, which are [not covered](#what-is-not-covered) |

## Durability

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Outbox and inbox][w-durability] | `MessageStoreCompliance`, `end_to_end_efcore_persistence` | In the database of the module, in the same commit | `MessagingTests`, `DurabilityTests` |
| [Recovery after a crash][w-durability-leadership-and-troubleshooting] | `DurabilityPassRecoveryCompliance`, `RecoverableIncomingCompliance` | Leases that expire | `MessagingTests`, `DurabilityTests` |
| A burst that is larger than one batch | `durable_local_queue_saturation` | Batches until nothing is due | `DurabilityTests` |
| A commit that was applied but reported an error | `Bug_5410…` | The event is handled once, and a feature does not report a conflict with itself | `DurabilityTests` |
| A dead letter that cannot be written | `DeadLetterMoveAtomicityCompliance` | Stays leased, and is given up after that without running again | `DurabilityTests` |
| Failures while the store is away | `InboxOutageMessageStore` | Workers try again; a host still stops | `DurabilityTests` |
| Chaos | `DurabilityChaosRig` | Connections are cut while two hosts work | `DurabilityTests` |
| Duplicates [of one message][w-tutorials-idempotency] | `efcore_eager_idempotency_rides_the_handler_transaction` | The inbox | `MessagingTests`, `DurabilityTests` |
| Duplicates [of one intention][w-durability-idempotency] | `DeduplicationStoreCompliance` | `[Job(Unique = true)]`, `[Job(UniqueFor = …)]` | `SchedulingTests`. For requests see [HTTP](#http) |
| [Dead letters][w-durability-dead-letter-storage] ([tutorial][w-tutorials-dead-letter-queues]): list, replay, discard, groups | `DeadLetterAdminCompliance`, `DeadLetterFailureGroupCompliance` | `IOperations` and `MapRyoikiOperations`: list, group, retry, correct, discard. `KeepDead` | `DeadWorkTests`, `OperationsTests` |
| Dead letters: archive, tags, history of replays | `DeadLetterAdminCompliance` | None | They can be filtered by name, cause and time. What was retried begins anew, with all its attempts |
| Dead letters: remove secrets before they are stored | `dead_letter_interceptor` | `[Secret]` on a property of an event or of `Args`. It is gone from the database as soon as the work is over, not only if it is dead, and so are the messages of its failures | `SecretTests` |
| [`Fault<T>`][w-handlers-error-handling] when a message is given up | `DurableFaultPublishingCompliance` | `GaveUp` returns an event, saved together with the end of the work | `FailureTests`, `DurabilityTests` |
| [Clearing and keeping messages][w-durability-managing] | `MessageStoreCompliance` | `KeepDone`, `KeepDead`. The tables come with the migrations of the module | `MessagingTests`, `DeadWorkTests` |
| [Roles of nodes][w-durability-node-roles] | `warmup_node_role_assignment_4569` | `WorkerOptions.Enabled` for a host that only answers requests, and `EveryHost` for whether it still hears of events | `ScheduleTests`, `EveryHostTests` |
| [Leaders][w-tutorials-leader-election], agents | `LeadershipElectionCompliance`, `NodePersistenceCompliance` | None | Leases need no leader |
| [Budgets for connections][w-durability-connection-budgets] | `connection_budgets_tests` | None | They depend on the server. Npgsql has metrics for its pool |
| [Actors][w-durability-actors] ([tutorial][w-tutorials-actors]) | `ActorTests` | None | A workflow with a `Key` on its events does the same work without a place in memory |

### EF Core

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [EF Core][w-durability-efcore], [transactional middleware][w-durability-efcore-transactional-middleware], [outbox][w-durability-efcore-outbox-and-inbox] | `transaction_middleware_mode_tests` | Every handler that returns a decision commits once | `PersistenceTests`, `BoardTests` |
| Isolation of transactions | `transaction_isolation_level_5207` | What is loaded is one moment, and the commit checks that it still holds | `ClockTests`, `PersistenceTests` |
| [Optimistic concurrency][w-tutorials-concurrency] | `Optimistic_concurrency_with_ef_core` | Every aggregate has a version; what was loaded is checked too. `[Feature(RetryOnConflict = …)]` | `PersistenceTests`, `HttpTests`, `FailureTests`. Constraints of the database: `ConflictTests` |
| Writes without loading | `set_based_operations_and_transaction_mode` | None | They go around versions, rules and events |
| [Operations][w-durability-efcore-operations] | `using_storage_return_types_and_entity_attributes` | `[Load]`, `Decision`, `Remove` | `PersistenceTests`, `SlideTests` |
| [Domain events][w-durability-efcore-domain-events] | `lightweight_domain_events_are_atomic_5262` | A decision holds its events | `MessagingTests`, `CoreTests` |
| [Query plans][w-durability-efcore-query-plans] | `batch_query_tests` | `[Specification]`, also in memory | `PersistenceTests`, `ValueQueryTests` |
| [Several queries in one round trip][w-durability-efcore-batch-queries] | `batch_query_tests` | None | Needs SQL for one provider at a time |
| [Migrations][w-durability-efcore-migrations] | | Those of EF Core | The tests of the sample run on its migrations: `HttpTests`, `CatalogTests` |
| [Initial data][w-durability-efcore-initial-data] | | A feature that the host calls | `CatalogTests` |
| [Tenants][w-durability-efcore-multi-tenancy] | `ConjoinedTenancyCompliance` | See [handlers](#handlers) | `ScopeTests` |

### Workflows

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Sagas][w-durability-sagas] ([tutorial][w-durability-saga-tutorial]), also [with EF Core][w-durability-efcore-sagas] | `GuidIdentifiedSagaComplianceSpecs`, `RevisionedSagaCompliance` | `[Workflow]` | `MessagingTests`, `DeadlineTests` |
| Timeouts, replaced and cancelled ones | `SagaTimeoutCancellationCompliance` | `[On(After = …)]`, `[On(At = …)]`. Only the latest one of a state counts | `DeadlineTests`, `MessagingTests` |
| A saga that is not found, late messages | `saga_not_found_usages` | Too early is retried and too late is given up, or `[On(IfMissing = …, IfLate = …)]` ignores them | `MessagingTests`, `WorkflowTests` |
| [Compensation][w-durability-saga-compensation] | `SagaCompensationCompliance` | States and transitions, and `[On]` for the event of a step that was given up (`GaveUp`) | `FailureTests`, `CatalogTests`. There is no undo stack: the state says what has to be undone |
| History, retention | `SagaHistoryCompliance`, `SagaRetentionCompliance` | `[Workflow(History = true, KeepEnded = …)]` | `WorkflowTests`. Steps are in a table of the workflow, not in one for all |
| Counting sagas, finding idle ones | `SagaCountCompliance`, `SagaIdleDiagnosticsCompliance` | Queries over `Reads`, and the history says when something happened last | `WorkflowTests` |
| [Fan-out and fan-in][w-durability-saga-fan-in] | `fan_in_actor_5666` | A `Key` on the events of the answers | `WorkflowTests` |
| [Patterns][w-durability-saga-patterns]: loops, polling | `SagaTests` | A state with a deadline that moves (`[On(At = …)]`) | `DeadlineTests` |
| [Parents and children][w-durability-saga-children] | `SagaChildrenCompliance` | None | Events with the ID of the other workflow, as between any two modules |
| [Changing sagas that are running][w-durability-changing-running-sagas] | | Names of events and jobs do not follow types | `DeadlineTests`, `CatalogTests` |
| Drawing the flow of a saga | `drawing_saga_flows_5670` | None | The states and what leads from one to the next are types |

## HTTP

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Endpoints][w-http-endpoints], [routing][w-http-routing], [JSON][w-http-json] | `posting_json`, `end_to_end` | `[Feature(Verb.Post, "/orders")]`. A prefix is a route group of the host. Only `System.Text.Json` | `HttpTests`, `ResponseShapeTests` |
| The HTTP method `QUERY` | `query_verb_support` | `[Feature(Verb.Query, "/orders/search")]`. It reads the body and never commits | `QueryMethodTests` |
| Unions as responses | `union_responses` | An `Error` is every other outcome, with its status | `HttpTests`. For one status with several shapes, list them with `[JsonDerivedType]` |
| [Query strings][w-http-querystring], [`[AsParameters]`][w-http-as-parameters] | `strict_query_string_binding` | The message, always strict | `DataTests` |
| [Validation][w-http-validation], [problem details][w-http-problemdetails] | `problem_details_usage_in_http_middleware` | `Error`, `IErrorMapper` | `HttpTests`, `DataTests` |
| [Exceptions][w-http-exception-handling] | `OnExceptionTests` | `Error`, and the exception handler of ASP.NET Core | `HttpTests`. Trying again after a conflict: `[Feature(RetryOnConflict = …)]`, `FailureTests` |
| [Authorization][w-http-security] | `authorize_method_convention_6582` | `[Require<TPolicy>]`, and `[Authorize]` on top of it | `HttpTests`, `EndpointTests` |
| [Antiforgery][w-http-antiforgery] | `AntiforgeryMetadataTests` | Every form, by ASP.NET Core | `RequestShapeTests` |
| [Rate limiting][w-http-rate-limiting] | `RateLimitingTests` | `[EnableRateLimiting]`, `[DisableRateLimiting]` | `EndpointTests` |
| [Output caching][w-http-output-caching] | `OutputCacheTests` | `[OutputCache]` | `EndpointTests` |
| [Response caching][w-http-caching] | `response_cache` | `[ResponseCache]`, or [`[Cached]`](concepts.md#cached-responses) for the memory of the host | `EndpointTests`, `CachedTests` |
| [Metadata, OpenAPI][w-http-metadata] | `open_api_generation` | Generated; attributes of ASP.NET Core replace it | `EndpointTests`, `DataTests` |
| [Paging][w-http-paging] | `paging_6281` | `ToPage` with a cursor | `PagingTests` |
| [Idempotency keys][w-http-deduplication] | `logical_deduplication_on_http_endpoints` | `[Feature(…, Idempotent = true)]`, always with the first answer, like `[DeduplicatedWithResponse]`. A repeat during the first request also gets it, not a 409. It is not marked as a repeat, and its body is always kept | `IdempotencyTests` |
| [Conditional requests][w-http-conditional-requests] | `conditional_requests_6273` | `[ETag]`, `[Load(IfMatch = …)]`. A missing `If-Match` that is required is a 400, not a 428. A response after a write has no new `ETag` | `PreconditionTests`, `ThemeTests`, `CatalogTests` |
| [Only validating][w-http-validate-only] | `validate_only_requests_6283` | `[Feature(…, ValidateOnly = true)]`, for each feature. There is no switch for all, because behaviors do not run | `PreconditionTests` |
| [Headers][w-http-headers], [cookies][w-http-parameter-binding], [forms][w-http-forms], [files][w-http-files], [raw bodies][w-http-raw-body] | `header_binding`, `strict_header_binding`, `binding_gaps_6276`, `using_form_parameters` | `[Header]`, `[Cookie]`, `[Feature(…, Form = true)]`, `IFormFile`, `[RawBody]`. What cannot be read is always a 400, never left out. A large upload is a `[RawBody] Stream`; the parts of a multipart form cannot be streamed | `RequestShapeTests` |
| [Claims as parameters][w-http-parameter-binding], `BindAsync` | `binding_gaps_6276` | `ICurrentUser`. A type of your own is a `[Value]` | `CatalogTests`, `ContextTests`, `DataTests` |
| [Streaming][w-http-streaming] | `streaming_handler_support`, `server_sent_events_keep_alive_6548` | `[Feature(…, Stream = …)]`, as JSON lines or server-sent events | `ResponseShapeTests` |
| Status codes, `Location`, [long operations][w-http-operation-status], [sagas][w-http-sagas] | `using_create_response…`, `operation_status_saga_storage_6284` | `Created<T>`, `Accepted<T>`. The status of a long operation is a feature that reads its workflow, and `KeepEnded` deletes that | `ResponseShapeTests`, `MessagingTests`, `WorkflowTests` |
| [Merge patch][w-http-patch] | `patch_requests_6277` | `Change<T>`, for each property. JSON Patch (RFC 6902) is not supported | `RequestShapeTests` |
| [Messages from an endpoint][w-http-messaging], [as a mediator][w-http-mediator] | `end_to_end` | A feature raises events and enqueues jobs like any other handler | `HttpTests`, `MessagingTests` |
| [Tenant of a request][w-http-multi-tenancy] | `tenant_detection_tests` | A scoped service that reads the request, used by the query filters | `ScopeTests` |
| [Content negotiation][w-http-conneg], [versions of an API][w-http-versioning] | `ContentNegotiationTests` | None | JSON only. A version is a route of its own |
| [Middleware][w-http-middleware] and [policies][w-http-policies] over all endpoints | `using_policies_and_attributes…` | Attributes on the module, or on the route group of the host | `EndpointTests`, `GeneratorTests` |
| [Fluent Validation][w-http-fluentvalidation] | `fluent_validation_middleware` | None | See [handlers](#handlers) |
| [Generated clients][w-http-generated-clients], NSwag | | The OpenAPI document | `DataTests` |
| [HTTP between applications][w-http-transport] | `TransportCompliance` | None | Not a broker, but the same: [not covered](#what-is-not-covered) |

## Running and testing

| Wolverine | Its tests | Ryoiki | Tests, or why not |
|---|---|---|---|
| [Traces, metrics][w-logging] | `executing_activity_spans_async_handler` | `Telemetry`, `[Traced]` for audited members | `MessagingTests`, `DeadWorkTests`, `SurroundingsTests` |
| Wire tap, log level of a message | `wire_tap_configuration` | A `[Behavior]`, or an `IEventTransport` around the one that is there | `SurroundingsTests`, `MessagingTests`. Levels are those of `ILogger` |
| [Health checks][w-health-checks] | `Wolverine.HealthChecks.Tests` | `AddHealthChecks().AddRyoiki()` | `MessagingTests`, `QueueTests` |
| [Application clock][w-durability-time-provider] | `scheduling_reads_the_application_clock_6174` | `TimeProvider` everywhere | `MessagingTests`, `TrackingTests` |
| Graceful shutdown | `buffered_local_queue_shutdown_waits_for_in_flight_5254` | Work is ended or given back | `MessagingTests`, `QueueTests`, `DurabilityTests` |
| [Tracked sessions][w-testing], letting time pass, stubs | `TrackedSessionTester` | `Track`, `RunUntil`, `ReplaceHandler`, `ReplaceJob`, `ClearWork` | `TrackingTests` |
| [Testing over HTTP][w-http-integration-testing] | `end_to_end` | `WebApplicationFactory`, with the same methods | `HttpTests`, `CatalogTests` |
| [Testing decisions][w-durability-unit-testing-aggregate-handlers] | | A decision is a method call; `ShouldBeAccepted`, `ShouldBeRejected` | `CoreTests` |
| [Analyzers][w-analyzers] | `wolv0001` to `wolv0004` | RYK001 to RYK014 | `IllegalCodeTests`, `CodeFixTests` |
| [Aspire][w-aspire] | | Nothing special: the module gets a connection string | The [sample](../samples/Shop/README.md) runs on it |
| [Generated code][w-codegen], [diagnostics][w-diagnostics] and [the command line][w-command-line], [extensions][w-extensions] | `CoreTests` | None | The code is generated by the compiler and can be read in the editor. Your own generators can add to a [module](extending.md#plugins-and-other-generators) |

## What is not covered

Ryoiki leaves these to others on purpose:

| Wolverine | Why not |
|---|---|
| [Brokers][w-messaging-transports], [claim checks][w-durability-claim-checks], [encryption][w-runtime-encryption], [heartbeats][w-runtime-heartbeats], [interoperability][w-tutorials-interop] | All modules run in one process on databases that they share with nobody. Replace `IEventTransport` to send events elsewhere |
| [Marten][w-durability-marten], [Polecat][w-durability-polecat], [Fisher][w-durability-fisher], event sourcing | An aggregate is its current state. Events tell others what happened |
| Message stores for [PostgreSQL][w-durability-postgresql], [SQL Server][w-durability-sqlserver] and others | There is one, on EF Core and without SQL for one provider. It is tested on PostgreSQL only |
| A database for each [tenant][w-tutorials-multi-tenancy] | One schema for each module, and each commit in one of them. Rows can be kept [apart](concepts.md#rows-that-not-everyone-may-see) |
| [Native AOT][w-aot], [serverless][w-serverless] | EF Core builds its queries at run time, and the workers need a host that stays |
| [gRPC][w-grpc], [SignalR][w-messaging-transports-signalr], [AI][w-ai], [F#][w-tutorials-fsharp], [Bobcat][w-testing-with-bobcat] | Outside of what Ryoiki is for. Each of them can call the `Handler` of a feature |

[w-ai]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/ai.md
[w-analyzers]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/analyzers/index.md
[w-aot]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/aot.md
[w-aspire]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/aspire.md
[w-codegen]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/codegen.md
[w-command-line]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/command-line.md
[w-diagnostics]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/diagnostics.md
[w-durability]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/index.md
[w-durability-actors]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/actors.md
[w-durability-changing-running-sagas]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/changing-running-sagas.md
[w-durability-claim-checks]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/claim-checks.md
[w-durability-connection-budgets]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/connection-budgets.md
[w-durability-dead-letter-storage]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/dead-letter-storage.md
[w-durability-efcore]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/index.md
[w-durability-efcore-batch-queries]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/batch-queries.md
[w-durability-efcore-domain-events]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/domain-events.md
[w-durability-efcore-initial-data]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/initial-data.md
[w-durability-efcore-migrations]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/migrations.md
[w-durability-efcore-multi-tenancy]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/multi-tenancy.md
[w-durability-efcore-operations]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/operations.md
[w-durability-efcore-outbox-and-inbox]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/outbox-and-inbox.md
[w-durability-efcore-query-plans]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/query-plans.md
[w-durability-efcore-sagas]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/sagas.md
[w-durability-efcore-transactional-middleware]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/efcore/transactional-middleware.md
[w-durability-fisher]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/fisher/index.md
[w-durability-idempotency]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/idempotency.md
[w-durability-leadership-and-troubleshooting]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/leadership-and-troubleshooting.md
[w-durability-managing]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/managing.md
[w-durability-marten]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/marten/index.md
[w-durability-node-roles]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/node-roles.md
[w-durability-polecat]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/polecat/index.md
[w-durability-postgresql]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/postgresql.md
[w-durability-saga-children]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/saga-children.md
[w-durability-saga-compensation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/saga-compensation.md
[w-durability-saga-fan-in]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/saga-fan-in.md
[w-durability-saga-patterns]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/saga-patterns.md
[w-durability-saga-tutorial]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/saga-tutorial.md
[w-durability-sagas]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/sagas.md
[w-durability-sqlserver]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/sqlserver.md
[w-durability-time-provider]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/time-provider.md
[w-durability-unit-testing-aggregate-handlers]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/durability/unit-testing-aggregate-handlers.md
[w-extensions]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/extensions.md
[w-grpc]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/grpc/index.md
[w-handlers]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/index.md
[w-handlers-batching]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/batching.md
[w-handlers-cascading]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/cascading.md
[w-handlers-dataannotations-validation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/dataannotations-validation.md
[w-handlers-discovery]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/discovery.md
[w-handlers-error-handling]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/error-handling.md
[w-handlers-fluent-validation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/fluent-validation.md
[w-handlers-middleware]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/middleware.md
[w-handlers-multi-tenancy]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/multi-tenancy.md
[w-handlers-persistence]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/persistence.md
[w-handlers-rate-limiting]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/rate-limiting.md
[w-handlers-return-values]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/return-values.md
[w-handlers-side-effects]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/side-effects.md
[w-handlers-sticky]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/sticky.md
[w-handlers-timeout]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/handlers/timeout.md
[w-health-checks]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/health-checks.md
[w-http-antiforgery]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/antiforgery.md
[w-http-as-parameters]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/as-parameters.md
[w-http-caching]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/caching.md
[w-http-conditional-requests]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/conditional-requests.md
[w-http-conneg]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/conneg.md
[w-http-deduplication]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/deduplication.md
[w-http-endpoints]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/endpoints.md
[w-http-exception-handling]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/exception-handling.md
[w-http-files]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/files.md
[w-http-fluentvalidation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/fluentvalidation.md
[w-http-forms]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/forms.md
[w-http-generated-clients]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/generated-clients.md
[w-http-headers]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/headers.md
[w-http-integration-testing]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/integration-testing.md
[w-http-json]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/json.md
[w-http-mediator]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/mediator.md
[w-http-messaging]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/messaging.md
[w-http-metadata]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/metadata.md
[w-http-middleware]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/middleware.md
[w-http-multi-tenancy]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/multi-tenancy.md
[w-http-operation-status]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/operation-status.md
[w-http-output-caching]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/output-caching.md
[w-http-paging]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/paging.md
[w-http-parameter-binding]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/parameter-binding.md
[w-http-patch]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/patch.md
[w-http-policies]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/policies.md
[w-http-problemdetails]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/problemdetails.md
[w-http-querystring]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/querystring.md
[w-http-rate-limiting]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/rate-limiting.md
[w-http-raw-body]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/raw-body.md
[w-http-routing]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/routing.md
[w-http-sagas]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/sagas.md
[w-http-security]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/security.md
[w-http-streaming]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/streaming.md
[w-http-transport]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/transport.md
[w-http-validate-only]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/validate-only.md
[w-http-validation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/validation.md
[w-http-versioning]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/http/versioning.md
[w-logging]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/logging.md
[w-messages]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messages.md
[w-messaging-broadcast-to-all-nodes]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/broadcast-to-all-nodes.md
[w-messaging-broadcast-to-topic]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/broadcast-to-topic.md
[w-messaging-endpoint-operations]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/endpoint-operations.md
[w-messaging-exclusive-node-processing]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/exclusive-node-processing.md
[w-messaging-expiration]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/expiration.md
[w-messaging-header-propagation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/header-propagation.md
[w-messaging-listeners]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/listeners.md
[w-messaging-message-bus]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/message-bus.md
[w-messaging-partitioning]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/partitioning.md
[w-messaging-policies]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/policies.md
[w-messaging-recurring]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/recurring.md
[w-messaging-scheduled-cancellation]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/scheduled-cancellation.md
[w-messaging-sending-error-handling]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/sending-error-handling.md
[w-messaging-subscriptions]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/subscriptions.md
[w-messaging-transports]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/transports/index.md
[w-messaging-transports-external-tables]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/transports/external-tables.md
[w-messaging-transports-local]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/transports/local.md
[w-messaging-transports-signalr]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/transports/signalr.md
[w-messaging-unknown]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/messaging/unknown.md
[w-runtime-encryption]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/runtime/encryption.md
[w-runtime-heartbeats]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/runtime/heartbeats.md
[w-serverless]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/serverless.md
[w-testing]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/testing.md
[w-testing-with-bobcat]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/guide/testing-with-bobcat.md
[w-tutorials-actors]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/actors.md
[w-tutorials-concurrency]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/concurrency.md
[w-tutorials-dead-letter-queues]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/dead-letter-queues.md
[w-tutorials-fsharp]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/fsharp.md
[w-tutorials-idempotency]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/idempotency.md
[w-tutorials-interop]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/interop.md
[w-tutorials-leader-election]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/leader-election.md
[w-tutorials-mediator]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/mediator.md
[w-tutorials-middleware]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/middleware.md
[w-tutorials-modular-monolith]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/modular-monolith.md
[w-tutorials-multi-tenancy]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/multi-tenancy.md
[w-tutorials-railway-programming]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/railway-programming.md
[w-tutorials-resiliency]: https://github.com/JasperFx/wolverine/blob/V7.4.3/docs/tutorials/resiliency.md
