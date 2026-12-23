# Diagnostics

All of these are errors. Together with the compiler's own CS8509 (a `switch` misses a case), which the package also turns
into an error, they enforce what C# alone cannot. Generated code is exempt. Editors offer a fix for RYK002 and RYK012.

| ID | Rule | Typical fix |
|---|---|---|
| <a id="ryk001"></a>RYK001 | States, entities and values are only created or changed by their own type; entities also by an aggregate. A state cannot be wrapped in a `Decision` elsewhere, because its events would be lost | Call a factory, a transition or `Parse` |
| <a id="ryk002"></a>RYK002 | No `default` or `new()` for an ID | `OrderId.New()`, or make it nullable |
| <a id="ryk003"></a>RYK003 | An aggregate is a `closed partial record`. Every record nested in it is a sealed state that passes `Id` on, and no state lives elsewhere | Move helper records out of the aggregate |
| <a id="ryk004"></a>RYK004 | Domain types are immutable all the way down | `init`, `EntityList`, `NonEmpty` or an immutable collection |
| <a id="ryk005"></a>RYK005 | Every state can be reached from a factory, and methods that are not private return `Decision<State>`, not the bare state | Add the transition, or remove the state |
| <a id="ryk006"></a>RYK006 | Only generated code writes rows, tracks them or calls `SaveChanges` | Query with `Reads`, change through decisions |
| <a id="ryk007"></a>RYK007 | A module does not reference another module | Reference its contracts assembly |
| <a id="ryk008"></a>RYK008 | A property has one type across all states, does not use a reserved column name, and can be stored. What becomes JSON, including events and job arguments, can be read back without loss. No two tables of a module get the same name | Rename it, refer to another aggregate by ID, or use a sealed record |
| <a id="ryk009"></a>RYK009 | One `[Module]` and at most one database class per assembly. Both are required once something needs them, such as an aggregate or a job. The modules of one host share no module name, event (name and version) or endpoint (verb and route) | Add the missing class, or rename one of the two |
| <a id="ryk010"></a>RYK010 | A feature, handler, job or workflow has a shape that can be wired up | The message says what is missing |
| <a id="ryk011"></a>RYK011 | A specification uses only what SQL can express | See below |
| <a id="ryk012"></a>RYK012 | A feature with a route has a `[Require<...>]` or `[Public]`, not both | `Require<SignedIn>`, or a policy of your own |
| <a id="ryk013"></a>RYK013 | The rules of a `[Value]` fit its type and can be met, and its pattern is a valid regular expression | Correct them, or implement `Check` |

## RYK010 in detail

Among others, it reports:

- a `Verb.Get` feature, or one with a `Query`, that returns a `Decision` or takes an `IJobScheduler`, because reads never commit;
- a cron expression that could not be run, or that names a day none of its months has, such as `0 0 31 2 *`;
- a handler that returns a state instead of a decision, because nothing would be saved;
- an event handler that returns a list of decisions, because they could not commit together with the event. A tuple can;
- a route placeholder without a matching message property;
- a `[Load]` by ID when the message has no property of that type, or several and no `Key`;
- a tuple that holds anything but decisions, or a `Respond` that does not take every new state;
- a `Respond` that returns a task, a `Result` or a `Decision`, because that itself would be sent as the response;
- a `[Load]` whose specification is about another state, cannot be filled, or loads a list without `Max`;
- a handler that returns a list of decisions but loads a single aggregate, which could change between their commits;
- a feature, event handler or job that commits and takes the `Handler` of a feature that commits as well;
- a policy about a state that the feature also loads as a list, because the policy would not see the list;
- a policy about a state that the feature does not load, because that part of it would never be asked;
- a workflow event without exactly one property of the workflow's ID type;
- a workflow with two handlers for the same event in one state, or two that start it, because only one could be called;
- a workflow that finds itself by a different `Key` for the same event in different states, because the state is not known yet;
- two handlers, jobs, events or endpoints with the same name;
- two features with the same verb and route. Different placeholder names or letter case do not make a route different.

## RYK008: table names

The table of an aggregate or workflow is its name in the plural, and the table of its child entities is its name followed by
the property's: `Cart.Items` is stored in `cart_items`, and so would be an aggregate named `CartItem`. `outbox`, `jobs` and
`inbox` belong to the module itself, so an aggregate cannot be named `Job`.

## RYK011 in detail

About the candidate, a specification may use its stored properties, comparisons, `&&`, `||`, `!`, null checks, `Any`, `All`
and `Count` over child entities, `Contains`, `StartsWith` and `EndsWith` on text, and another specification's
`IsSatisfiedBy`. Everything that does not involve the candidate is evaluated first and sent as a parameter.

Compare value objects themselves, not their `Value`: `line.Sku == Sku`.
