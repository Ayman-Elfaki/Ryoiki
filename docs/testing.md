# Testing

Most of a module needs no database to be tested: a decision is a method call, and `ShouldBeAccepted` and `ShouldBeRejected` say what
came of it. This page is about the rest, the events and jobs that run later. `Ryoiki.Testing` runs them by hand, so that a test
knows when they are done.

Turn the workers off, and give the application a clock that you can set:

```csharp
builder.ConfigureTestServices(services =>
{
    services.Replace(ServiceDescriptor.Singleton(new WorkerOptions { Enabled = false }));
    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
});
```

## What an action causes

`RunDueWork` runs everything that is due, and what that causes in turn. `Track` does the same after an action, and tells what ran:

```csharp
var work = await app.Services.Track(() => client.PostAsync($"/orders/{id}/place", null));

Assert.Equal(id, Assert.Single(work.EventsOf<OrderPlaced>()).OrderId);
Assert.Equal("send-receipt", Assert.Single(work.Jobs).Name);
```

- What was due before the action is done first and does not count.
- The test fails if any attempt fails, and says which and why. With `allowFailures: true` they are in `work.Failures` instead.
- What a rule skips is no failure. Its outcome is a `Done` with the reason in `Skipped`.
- Handlers that run on [every host](concepts.md#on-every-host) run too. Their attempts have the name of the `Handler`, and do not count as those of the
  event, so they are in `Attempts` and `Failures` but not in `Events`.
- `Attempts` has every attempt in order, `Events` and `Jobs` the last one of each. `Read<T>()` returns the event or the arguments.
- The `ryoiki.changed` of [cached responses](concepts.md#cached-responses) is not there. With the workers off nothing is cached, so a test always sees what is saved.
  Set `EveryHost = true` as well to test with the cache.
- Tests that run at the same time do not see each other's work, as long as each has its own database.

## Letting time pass

Setting the clock three days ahead makes everything due at once. `RunUntil` goes from one due time to the next instead, so timeouts,
retries and recurring jobs run in their order and at their time:

```csharp
await app.Services.RunUntil(clock.GetUtcNow().AddDays(3), clock.SetUtcNow);
```

Inside `Track` it tells what happened on the way.

A retry comes up to 20 % later than `RetryDelay` says, at random. Set `Jitter = 0` in the `WorkerOptions` of a test that sets
the clock to an exact time. A paused queue is paused in tests as well, until the clock says otherwise.

Every step looks into all queues, which takes about 25 ms in the sample. A job that recurs every minute makes three days more than
4,300 steps, or two minutes. If the order does not matter, set the clock yourself and call `RunDueWork`: a recurring job then runs
once, however much time has passed.

## Something else in place of a handler

A handler or job that calls another system can be replaced. The rest runs as it is:

```csharp
services
    .ReplaceHandler("orders.SendReminder", (envelope, cancellationToken) => Task.CompletedTask)
    .ReplaceJob<SendReceipt.Args>("orders.send-receipt", (args, cancellationToken) => { sent.Add(args.Order); return Task.CompletedTask; });
```

It counts as done unless it throws. Then the `[OnError]` rules and the `GaveUp` of the real one apply, so a test can let an exception
decide what happens next. A handler that is done is not called again when another
one of the same event fails. A name that does not exist is an error.

## One database for several tests

`ClearWork` deletes the events and jobs of every module, and the proof of what was handled. Everything else stays, also workflows, but
their deadlines are jobs and never come any more. A database of its own for each test, copied from a migrated one, is safer and lets them run at the same time.
