---
title: For AI agents
description: How an AI coding agent should use this documentation, and the rules it must not break when writing code on Rosetta.
---

# For AI agents

This page is for AI coding agents (and people briefing them) working in an application built on Rosetta. Rosetta's
source isn't in that application's repository: this documentation is the reference.

## Read the documentation, not the decompiled packages

| URL | Contents |
|---|---|
| [`/llms.txt`](https://si-informational-systems.github.io/Rosetta/llms.txt) | an index of every page, with a one-line summary each |
| [`/llms-full.txt`](https://si-informational-systems.github.io/Rosetta/llms-full.txt) | **the whole documentation in one Markdown file**: fetch this once per task |
| any page + `index.md` | that page as Markdown, e.g. [`/concepts/projections/index.md`](https://si-informational-systems.github.io/Rosetta/concepts/projections/index.md) |

For a specific question, start from: [Recipes](guides/recipes.md) (how do I…),
[Troubleshooting](guides/troubleshooting.md) (an error message), [API reference](reference/api.md) (a signature),
[Configuration reference](reference/configuration.md) (a key or a derived name).

## Add this to the application's agent instructions

Paste into the application's `CLAUDE.md` / `AGENTS.md`, adjusting the version:

```markdown
## Rosetta (SI.Rosetta.* 1.42)

This app's domain and read models are built on Rosetta (F# DDD + Event Sourcing + CQRS projections).
Docs: https://si-informational-systems.github.io/Rosetta/ — fetch /llms-full.txt for the whole reference
before changing Aggregates, events, Policies, Projections or their registration. Follow its Guidelines; never
change a stored event's name or shape without an [<EventType>] or an upcaster.
```

## The rules

Breaking one of these compiles fine and fails at runtime, or corrupts data later.

**Messages**

1. Every command and event DU case wraps **exactly one record**; commands DUs implement `IAggregateCommands`, events
   DUs `IAggregateEvents`; use `[<RequireQualifiedAccess>]`.
2. An event is stored under its **record's** name (or `[<EventType("…")>]`), never the case name. Within a DU, stored
   names must be unique.
3. **Never rename an event record that has stored events** unless it keeps `[<EventType("OldName")>]`. Never remove a
   case whose events are stored (Aggregates can't load them). Add new event records with an `[<EventType>]`.
4. Field changes beyond adding/removing a field need an `IEventUpcaster`, registered in **every** service that reads the
   events, tested with `UpcastingTestKitBase`.

**Aggregates**

5. `ApplyEvent` only assigns state; it never validates or throws. It sets `Id` in the creating event.
6. Rules live in `Execute`; violations raise `DomainException.Named("SpecificName", "message")`, never a plain
   `DomainException("…")` or another exception type.
7. Every command is **idempotent**: compare with the state and apply nothing on a repeat.
8. Aggregates read no clock and do no I/O; time and actor come in the command.
9. Each handler has a marker interface `I{X}AggregateHandler` inheriting `IAggregateHandler`, and one constructor
   parameter: `IEventSourcedAggregateRepository` or `IStateBasedAggregateRepository` (not `IAggregateRepository`), with
   `do base.AggregateRepository <- repo`.
10. Create commands go to `IdempotentlyCreateAggregate`, all others to `IdempotentlyUpdateAggregate` (which raises
    `{Aggregate}DoesNotExist`).
11. Ids are `{PluralCategory}-{id}`: the id is the KurrentDB stream.
12. Resolve a fresh handler per command. It already retries a conflict at once (`ConflictRetries`, 3 times); a
    `ConcurrencyException` (`SI.Rosetta.Common`) that still reaches the caller is retried later, with a fresh one.
13. A state with `[<Snapshot(n)>]` keeps everything in public `member val … with get, set` properties (no
    `let mutable`, no private setters); raise the attribute's `Version` when `ApplyEvent` changes what it builds.

**Outbox**

14. Integration events go to the outside world through an `IOutboxPublisher` registered with `UseOutboxPublisher`
    (next to `UseOutboxWith`). `PublishAsync` gets an `OutboxPublication`, the event already decoded (`Event`, the
    union case; `EventRecord`; `EventJson` as stored): keep no mapping from Aggregates to unions. It returns only once
    the broker has the event (publisher confirms), and sends `EventId` as the message id; consumers dedupe on it
    (delivery is at least once).

**Policies**

15. A reaction to events ("when X happens, do Y") is a Policy in the domain service, not a Projection Handler: it
    inherits `Policy<'TEvents>`, has exactly one `[<ReactsTo("$ce-…")>]` and one `IAmHandledBy<Handler, 'TEvents>`
    (from `SI.Rosetta.Policies`) per handler. Each handler implements `IPolicyHandler<'TEvents>` and does the whole
    reaction in `Handle(event, origin)`, taking what it needs from DI (a bus, an Aggregate Handler). Registered with
    `UsePolicies<KurrentDB>`.
16. Handlers are idempotent: when one throws, the event is handled again by every handler, from the first, and an event
    can be delivered again or replayed. Every command they send is idempotent, with ids derived from the event; a bus
    message gets `origin.CommandId key` as its id, key being the Aggregate it goes to (`CommandId index` only when the
    event alone decides the commands, never for a list from a query).
17. A policy never depends on the order of events: retried, redelivered and replayed parked events come late, and
    several instances share its group.
18. A policy reacts from the moment its group is created, not to history; renaming a policy creates a new group (keep
    the old one with `Group = "OldName"`). An event that fails every retry is parked: set `ReplayParkedOnStart = true`
    on its `[<ReactsTo>]` so the deployment of the fix replays them, and restart to replay by hand. Never KurrentDB's
    *Replay Parked Messages*: it empties the parked stream first, so a KurrentDB restart loses the events. Alert on
    the gauge `rosetta.policy.parked_events`, not on KurrentDB's parked count.

**Projections**

19. A Projection inherits `Projection<'TEvents>`, has exactly one `[<HandlesStream("$ce-…")>]`, one
    `IAmHandledBy<Handler, 'TEvents>` per Handler (same DU), and one `IProjectInto<ReadModel>` per read model it owns.
20. Handlers write read models only through `INoSqlStore`/`ISqlStore`, never a raw database session (that escapes the
    event's transaction and makes retries double-apply). A Handler takes one store kind; never both.
21. Updates are load → change → store; check `isNull (box x)` after `LoadAsync`.
22. Commands in reaction to events belong in a Policy (rule 15). Any other side effect in a Handler (a message, an
    HTTP call) must be idempotent: a failed event is handled again (at once on a conflict, then after a backoff).
23. Changing what a Handler writes into existing read models requires bumping `[<ProjectionVersion(n)>]`. A Projection
    with a version above 0, or reading a `cp-` stream, must declare its read models with `IProjectInto` (registration
    fails otherwise); `[<RebuildWithoutClearing>]` only when every Handler overwrites whole documents or rows.
24. Document read models (RavenDB/MongoDB) have a single string `Id`; composite `[<Key>]`s are PostgreSQL only.
25. PostgreSQL tables (read models, and the states of state-based Aggregates) are created by the app's migrations
    (Rosetta only checks them): a column per field, `not null` unless `option`, a primary key on exactly the key columns.
26. Custom Projection streams start with `cp-`; the Projections assembly has a `{Aggregate}Stream` literal for each
    source Aggregate. The Projections of a `cp-` stream run in the application that defines its Custom Projection;
    renaming a `cp-` stream also bumps their `[<ProjectionVersion>]`.

**Tests**

27. Aggregates: `TestKitBase<Handler>`; `Given(events…)`, `When(command)`, then exactly one of `Then(events…)`,
    `Then(produced, published)`, `ThenNoEvents()`, `ThenError("Name")`. Commands need `Id: string`.
28. Projections: `TestKitBase<Projection, Handler, Events>`; `do! this.Given(…)`, `do! this.Then(expectedReadModel)`;
    override `ConfigureServices` for a Projection's other Handlers.
29. Policies: `TestKitBase<Policy, Handler, Events>`; register fakes (a bus) in `ConfigureServices`, `do! this.Given(…)`,
    then assert on the fakes; `this.Origins` has each event's origin (its `CommandId`s).
30. Test projects are xUnit v3 executables (`<OutputType>Exe</OutputType>`).

**Deployment**

31. A new event: deploy the Projections and the Policies that read it before the Aggregates that write it (an older
    Policy skips an event it has no case for, and never reacts to it).

## Where things are decided

| Question | Answer |
|---|---|
| Event-sourced or state-based? | [Aggregates → Choosing](concepts/aggregates.md#choosing) |
| Documents or PostgreSQL? | [Projections → Choosing the store](concepts/projections.md#choosing-the-store) |
| What does a failure do at runtime? | [Projections at runtime](concepts/projections.md#projections-at-runtime), [Policies → Retries and parking](concepts/policies.md#retries-and-parking) |
| Projection Handler or Policy? | [Policies → Why not a Projection](concepts/policies.md#why-not-a-projection) |
| How do integration events reach the broker? | [Outbox → Publishing the events](concepts/outbox.md#publishing-the-events) |
| When does a Custom Projection relink, or a Projection rebuild? | [Custom Projections → Deployment](concepts/custom-projections.md#how-the-javascript-projections-are-deployed) |
| Which package goes where? | [Installation](getting-started/installation.md) |
| How is a name derived (stream, collection, table, checkpoint, group)? | [Configuration reference → Names](reference/configuration.md#names-rosetta-derives) |

When a domain question is open (which Aggregate owns a rule, what the rule is), ask the people who know the domain
rather than guessing.
