---
title: Testing
---

# Testing

Most of what matters is in the domain, and the domain is plain C#. It needs no database, no mocks and no host.

## Decisions

Call the method, and look at the decision:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/test-domain.cs)]

`ShouldBeAccepted` returns the new state, and fails with the error if the decision was rejected. `ShouldBeAccepted(out var events)` also has the events. `ShouldBeRejected<DomainError>()` returns the error. They
are in the package `Ryoiki.Testing`.

Two states are equal if they have the same ID. To compare everything in them, use `ShouldHaveSameContentAs`.

You do not have to test what cannot happen. That a cancelled order cannot be placed needs no test, because it does not compile.

## Everything together

A test of a whole request should use the real thing: PostgreSQL in a container, and `WebApplicationFactory` for the host. An in-memory database has no constraints and no transactions, and these are
what you want to test here.

The background is the hard part, because nobody knows when a worker is done. So turn the workers off, use a clock that you can set, and run the work yourself:

```csharp
builder.ConfigureTestServices(services =>
{
    services.Replace(ServiceDescriptor.Singleton(new WorkerOptions { Enabled = false }));
    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
});
```

[!code-csharp[](~/generated/test-audit.cs)]

`RunDueWork` runs everything that is due, and what that causes in turn. When it returns, all of it is done. There is no `Thread.Sleep` and no waiting in a loop.

## What did it cause?

`Track` runs an action and everything that follows from it, and tells you what that was:

```csharp
var work = await app.Services.Track(() => client.PostAsync($"/orders/{id}/place", null));

Assert.Equal(id, Assert.Single(work.EventsOf<OrderPlaced>()).OrderId);
Assert.Equal("send-receipt", Assert.Single(work.Jobs).Name);
```

If something fails on the way, the test fails and says what.

## Three days in a moment

A [workflow](workflows.md) that waits for three days does not need a test that does:

```csharp
await app.Services.RunUntil(clock.GetUtcNow().AddDays(3), clock.SetUtcNow);
```

This goes from one due time to the next. The reminder comes after two days, the end after three, and what follows after that.

## Remember

- Test rules with plain method calls.
- Test the rest against a real database, with the workers off.
- `RunDueWork`, `Track` and `RunUntil` make the background predictable.

Next: [Watching it run](observability.md). More about these helpers is in [Testing in detail](../testing.md).
