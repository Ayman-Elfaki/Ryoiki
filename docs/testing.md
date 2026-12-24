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
- `Attempts` has every attempt in order, `Events` and `Jobs` the last one of each. `Read<T>()` returns the event or the arguments.
- Tests that run at the same time do not see each other's work, as long as each has its own database.

## Letting time pass

Setting the clock three days ahead makes everything due at once. `RunUntil` goes from one due time to the next instead, so timeouts,
retries and recurring jobs run in their order and at their time:

```csharp
await app.Services.RunUntil(clock.GetUtcNow().AddDays(3), clock.SetUtcNow);
```

Inside `Track` it tells what happened on the way.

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

It counts as done unless it throws, and then it is retried like the real one. A handler that is done is not called again when another
one of the same event fails. A name that does not exist is an error.

## One database for several tests

`ClearWork` deletes the events and jobs of every module, and the proof of what was handled. Everything else stays, also workflows, but
their deadlines are jobs and never come any more. A database of its own for each test, copied from a migrated one, is safer and lets them run at the same time.
