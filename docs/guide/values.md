---
title: IDs and values
---

# IDs and values

Look at this method:

```csharp
void AddLine(Guid order, Guid product, string sku, int quantity, decimal price)
```

Nothing stops you from swapping the two GUIDs, or from passing a quantity of -3. Every method that takes such parameters has to check them again, or hope that someone else did.

Ryoiki gives each of them a type of its own. A value of that type has been checked, always.

## IDs

<div class="code-label">You write</div>

```csharp
[Id]
public readonly partial record struct OrderId;
```

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/order-id.cs)]

- An `OrderId` and a `CustomerId` are different types, so swapping them does not compile.
- `OrderId.New()` makes a new one. It is a version 7 GUID, which begins with the time. New rows therefore end up at the end of an index, and not somewhere in the middle.
- There is no empty ID. C# lets you write `default` for every struct, but for an ID that is an error (`RYK002`).
- In JSON, in a route and in the database it is a plain GUID.

## Values

<div class="code-label">You write</div>

[!code-csharp[](~/generated/order-values.cs)]

<div class="code-label generated">Ryoiki generates, for <code>Sku</code></div>

[!code-csharp[](~/generated/sku.cs)]

The constructor is private, so `Parse` is the only way in, and it returns a `Result`:

```mermaid
flowchart TB
    I["' bean-eth '"] --> T["Trim"] --> N["Normalize<br/>(yours)"] --> R["MinLength, MaxLength,<br/>Pattern, Min, Max"] --> C["Check<br/>(yours)"]
    C -->|fine| V["Sku 'BEAN-ETH'"]
    R -->|problem| E["Error.Validation"]
    C -->|problem| E
```

- **`Normalize`** cleans up the input before it is checked. Here `bean-eth` and `BEAN-ETH` are the same SKU.
- **`Check`** adds a rule that the attribute cannot express, such as the two decimals of `Money`.

Both are partial methods. If you do not implement one, the compiler removes the call.

### You rarely call Parse

If a message of a feature has a `Sku`, the endpoint parses it. All the problems of a request are collected into one answer, so a form can show them all at once:

```json
{
  "title": "The request is invalid.",
  "status": 400,
  "errors": {
    "sku": ["Is not in the expected format."],
    "quantity": ["Must be at least 1."]
  },
  "code": "validation"
}
```

The OpenAPI document describes the lengths, bounds and patterns too, so clients know them in advance. It leaves them out for a value with a `Normalize`, such as `Sku`, because that accepts input that breaks them.

### Stored values are not checked again

`Rehydrate` in the generated code skips the rules. It is only for reading from the database. If you make a rule stricter tomorrow, the rows of today can still be read. Your own code cannot call it (`RYK001`).

## When to use what

| You have | Use |
|---|---|
| Something that you refer to | `[Id]` |
| One value with rules, or one that must not be mixed up | `[Value<T>]` |
| Several values that belong together, such as an address | An immutable `record`. It is stored as JSON, or with [`[Columns]`](../concepts.md#records-in-columns) in columns that queries can look into |
| Something with an identity that lives in something else | [`[Entity]`](aggregates.md#entities) |

Next: [Aggregates](aggregates.md). All the rules are in [Concepts](../concepts.md#ids-and-values).
