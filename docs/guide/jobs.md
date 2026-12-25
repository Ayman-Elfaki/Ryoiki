---
title: Jobs
---

# Jobs

A job is work for later: tonight, in three days, or as soon as someone has time for it.

## On a schedule

<div class="code-label">You write</div>

[!code-csharp[](~/generated/expire-drafts.cs)]

Every night at three (in UTC, unless you name a `TimeZone`) this cancels up to 100 drafts that were opened more than 30 days ago. `Every = "00:01:00"` instead of `Cron` runs every minute.

If you have three hosts it still runs once. Runs do not overlap either: if one takes longer than expected, the next one is skipped.

It returns a list of decisions, so each draft is saved on its own. If someone is changing one of them at this very moment, only that one is skipped, and the next run finds it again.

## On demand

A job with `Args` waits until someone queues it:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/remind-of-draft.cs)]

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/remind-of-draft-generated.cs)]

These methods are typed. You cannot queue a job with the wrong arguments. `Cancel` and `Reschedule` are there because the job has a `Key`: it says which one you mean.

<div class="code-label">You write, where a draft is opened</div>

[!code-csharp[](~/generated/open-order.cs)]

`Enqueue` only adds a row to the table `jobs`, **in the same commit** as the new order. If the order is not saved, there is no reminder.

This one job shows everything that a key is good for:

```mermaid
flowchart TB
    O["OpenOrder"] -->|Enqueue: in a day| J(["remind-of-draft<br/>key: order 1"])
    A["AddProduct"] -->|Reschedule: a day from now| J
    P["PlaceOrder"] -->|Cancel| J
    J -->|nobody did anything for a day| R["Reminder"]
```

## The life of an event or a job

Events and jobs work in the same way. Both are rows with a time at which they are due, and a worker takes them:

```mermaid
stateDiagram-v2
    state "Waiting" as Waiting
    state "Leased by a worker" as Leased
    state "Done" as Done
    state "Dead" as Dead
    [*] --> Waiting: committed with a decision
    Waiting --> Leased: due, and a worker is free
    Leased --> Done: it worked, or a rule says Skip
    Leased --> Waiting: it failed, try again later
    Leased --> Waiting: its worker died, the lease is over
    Leased --> Dead: too many attempts, or a rule says GiveUp
    Dead --> Waiting: someone retries it
    Waiting --> Done: cancelled or expired
    Done --> [*]
```

- **Leased** means: this worker has it for a minute, and nobody else takes it. If the worker dies, the minute ends, and another one takes over. Nobody has to notice.
- **Try again** happens after 2 seconds, then 4, 8, and so on up to 5 minutes. After 16 attempts, or about 45 minutes, it is dead.
- **Dead** does not mean gone. It is still there, with the reason. See [When something fails](failures.md).

Like events, jobs run **at least once**. A worker can die after the work and before writing it down. So a job should look at how things are, instead of believing its arguments: "cancel the drafts
that are old" can run twice without harm, "add 10 to the stock" cannot.

## What runs next to what

The jobs of a module run one after another on a host, so a slow one holds up the others. Give it a queue of its own, and say in the host how that one runs:

```csharp
[Job("send-receipt", Batch = 50, Queue = "mail")]
```

```csharp
workers.Queue("mail", mail =>
{
    mail.Parallelism = 4;
    mail.Limit = new(100, TimeSpan.FromMinutes(1));
});
```

| You want | Write |
|---|---|
| Several at the same time | `Parallelism` of the queue |
| Not more than 100 in a minute, on all hosts together | `Limit` of the queue |
| 50 in one go | `Batch = 50`, and `Handle` takes a list of `Args` |
| Never two at once for the same order | `Key` |
| Only the newest one for the same order | `Unique = true` |
| Nothing at all if it is too late | `ExpiresAfter` |
| More time than a minute | `Timeout` |

## Remember

- A job is a row in the database, saved with your decision.
- It runs at least once, so write it in a way that a second time does no harm.
- With a `Key` you can change your mind.

Next: [Workflows](workflows.md). All the options are in [Concepts](../concepts.md#jobs).
