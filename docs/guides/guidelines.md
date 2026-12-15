---
title: Guidelines
description: How to design with Rosetta — domain, events, policies, projections, read models, operations and tests.
---

# Guidelines

The rules Rosetta's design assumes, and the lessons of the applications built on it.

## Domain

- **Keep the business rules in the Aggregate** (`Execute` and its domain methods). Aggregate Handlers only route
  commands to create or update; APIs and bus handlers only build commands and map outcomes.
- **Aggregates are pure.** No clock, no I/O, no services: everything a rule needs is in the command (who issued it,
  when, the prices it was quoted). Tests then fix time in the command, and replays are deterministic.
- **`ApplyEvent` only assigns.** No checks, no exceptions: events are facts already decided, and replaying them must
  always succeed.
- **Make every command idempotent.** Compare it with the state; when the state already reflects it, apply nothing.
  A create command that finds the Aggregate with the same data is a no-op; with different data it's a named error.
- **Name every business error** with `DomainException.Named(name, message)`, PascalCase and specific
  (`ReservationAlreadyCancelled`), and assert each one in a test.
- **One Aggregate per command.** A command changes one Aggregate; what follows in others is a
  [Policy](../concepts/policies.md) reacting to its events with the next command, not a transaction across Aggregates.
- **Ask when the model is unclear.** If it isn't obvious which Aggregate owns a rule, or what the rule is, settle it
  with the domain experts before coding it.
- **Use the domain's words** for Aggregates, commands, events and errors, and keep them consistent across the API,
  the events and the read models.

## Events

- **Give every event record an `[<EventType>]`** with its current name from the start, so the record can be renamed.
- **Never rewrite stored events.** Add fields freely; rename records with `[<EventType>]`; anything else is an
  [upcaster](../concepts/event-evolution.md#upcasters).
- **Put what consumers need in the event.** A Projection reads only its own stream, so data from another Aggregate it
  needs travels in the event (copied from the command).
- **Deploy readers before writers**: the Projections (and other consumers) that read a new event before the
  Aggregates that write it.
- **Integration events are a contract.** What goes in `PublishedEvents` is read by other services: change it as
  carefully as a public API.

## Persistence

- **Event-source an Aggregate** when its history matters or others react to its events; **state-based** when only the
  current state matters. State-based Aggregates feed no Projections. Both kinds have optimistic concurrency in every
  store: a write never overwrites another command's (`ConcurrencyException`).
- **Ids are `{PluralCategory}-{id}`**: they're the stream names, and the category feeds `$ce-{PluralCategory}`.
- **Retry `ConcurrencyException` with a backoff.** The handler already ran the command again at once, 3 times, on the
  reloaded state; what reaches the caller is a hot Aggregate: run the command again later with a fresh handler (see
  [Recipes](recipes.md#handle-commands-from-a-message-bus)), or let the bus redeliver it.
- **Use the Outbox** for integration events, published by an `IOutboxPublisher` registered with `UseOutboxPublisher`,
  with the Outbox `Id` as the message id; consumers dedupe on it (delivery is at least once).
- **Snapshot only long-lived Aggregates** (`[<Snapshot(n)>]`, thousands of events), and raise its `Version` when
  `ApplyEvent` changes what it builds.

## Projections

- **One Projection per purpose**, declaring every read model it writes with `IProjectInto<…>`. A read model has one
  owner; a document the API writes too isn't declared (a rebuild would delete it), so a Projection whose only read
  models the API also writes can be rebuilt only with `[<RebuildWithoutClearing>]` (below).
- **Handlers only write read models.** A command in reaction to an event is a [Policy](../concepts/policies.md), in
  the domain service. Any other effect (a message, an HTTP call) runs again when the event is retried (at once on a
  conflict, then after a backoff): make it idempotent and quick.
- **Load before updating, and decide about missing.** A missing document the stream itself creates is a bug: fail (the
  Projection retries and then reports Faulted). Skipping silently hides it.
- **Bump `[<ProjectionVersion>]`** whenever a Handler changes what it writes into existing read models.
- **A Projection that can be rebuilt declares what to empty.** One with `[<ProjectionVersion>]` above 0, or one that
  reads a `cp-` stream (linked again when its Custom Projection changes), is rebuilt by replaying its stream. Without
  `IProjectInto` read models to empty first, every `+1`, appended item and load → change → store would apply twice, so
  registering it fails. Mark it `[<RebuildWithoutClearing>]` only when every Handler overwrites whole documents or rows.
- **Rebuild large read models side by side.** A rebuild empties them in place, so they're partial until the Projection
  catches up. When that matters, write into a new read model type (a new collection or table), and switch the queries
  over once it has caught up.
- **Keep document read models on a string `Id`.** Composite keys work in PostgreSQL only.
- **Choose the store per read model**: documents for screens (read whole, by id or index), PostgreSQL tables for SQL
  analytics and reports.
- **Scale by splitting.** A Projection is a single consumer of its checkpoint: run each in one instance, and spread
  Projections over hosts.
- **Watch them**: the `rosetta-projections` health check, or an alert on `rosetta.projections.unhealthy > 0`. A Faulted
  Projection doesn't stop the application, so something must notice.
- **Keep a `cp-` stream's Projections with its Custom Projection**, in the application that defines it, so a changed
  definition rebuilds them before they read the relinked stream.
- **Skip unknown events only on purpose.** `[<SkipUnknownEvents>]` suits a Projection that cares about a few events
  of a busy stream; on one that should handle everything it hides a missing case.

## Policies

- **A Policy for every "when this happens, do that"** across Aggregates or services, named after what it does
  (`VoucherPolicy`), in the domain service next to the Aggregates whose commands its handlers send. Not in a Projection
  Handler: it has no read model to write, and mustn't replay history.
- **A handler decides from the event**, and what it can query; it does the same for the same event, as it runs again on
  every retry (with the handlers before it), delivery and replay. Copy what it needs into the event rather than querying
  a read model that may lag.
- **Make its handlers idempotent, and their commands too, with ids from the event** (`Vouchers-42` for
  `Reservations-42`); give bus messages `origin.CommandId key` as their id, key being the Aggregate the command goes to
  (a list from a query can change between deliveries, so never its index). Delivery is at least once.
- **One reaction per handler**, when a Policy does several things: a handler that fails makes the ones before it run
  again, so keep each one cheap to repeat.
- **Never depend on order.** Retried, redelivered and replayed events come late, and instances react side by side;
  let the Aggregates' rules settle a command that comes too early or too late.
- **A policy starts from now.** It reacts to the events stored once its group exists. Past events that need its
  reaction get it once, from a migration, or by starting its group earlier.
- **In the handler, a `DomainException` is an outcome**: log it, don't throw it, or the event is retried and parked for
  a rule that will say no again.
- **Watch the parked events**: alert on the gauge `rosetta.policy.parked_events` (> 0 until they're replayed), find the
  cause in the Error log, fix it, and let `ReplayParkedOnStart = true` replay them as the fix is deployed. Not
  KurrentDB's *Replay Parked Messages*: it empties the parked stream before the events are handled, so a KurrentDB
  restart loses them. A parked event is a reaction that didn't happen.
- **Rename a policy with its group**: `[<ReactsTo("…", Group = "OldName")>]`, or the new name starts a new group from
  the stream's end.

## PostgreSQL read models

- **The app's migrations own the tables**, run before the Projections start. Rosetta checks them, it never creates
  or changes them.
- **Match the table to the record**: `not null` unless `option`, `timestamptz` for dates, `numeric` for `decimal`,
  `jsonb` for nested records; a primary key on exactly the key columns.
- **Only the Projection writes its tables**, and nothing outside them references them with foreign keys (a rebuild
  truncates them).
- **Projections store by key; queries do the SQL.** Aggregate, join and filter on the query side.

See [PostgreSQL read models](../concepts/postgresql.md#guidelines-for-postgresql-read-models) for the details.

## Testing

- **Every Aggregate** with the Aggregates TestKit: each command's change, its idempotent repeat (`ThenNoEvents`),
  and every named error (`ThenError`).
- **Every Policy** with the Policies TestKit: the commands for each event it reacts to, and none for the others.
- **Every Projection** with the Projections TestKit (PostgreSQL ones too); **every upcaster** with the Upcasting
  TestKit.
- **A few integration tests** for what memory can't check: a PostgreSQL schema against its read models, a MongoDB
  replica set, Custom Projections in KurrentDB, your `IOutboxPublisher` against the broker.
- **Test data in one place**: default commands and events per Aggregate, fixed ids and time.

## Operations

- **Run KurrentDB with projections on** (`$by_category` for the category streams, and Custom Projections).
- **MongoDB as a replica set**, even a single node.
- **Return `Environment.ExitCode`** from an F# `main` when using `StopApplicationOnFailure()`.
- **Export telemetry** (`SI.Rosetta` source and meter) to see a request through to every read model it changes and
  every command a policy gives for it.
- **Add both health checks** in a service that runs both: `AddRosettaProjections()` and `AddRosettaPolicies()`.
