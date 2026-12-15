---
title: Telemetry
description: Every span, metric and log Rosetta emits.
---

# Telemetry

Rosetta uses .NET's `ActivitySource` and `Meter`, both named **`SI.Rosetta`** (`RosettaTelemetry.Name`). Nothing is
recorded until something listens. See [Observability](../concepts/observability.md) to export them.

## Spans

| Name | Kind | Tags | Status |
|---|---|---|---|
| `{Aggregate} {Command}` (`Person RegisterPerson`) | Internal | `rosetta.aggregate`, `rosetta.aggregate.id`, `rosetta.command`, `rosetta.events` (stored, when any), `rosetta.outcome` (`handled`, `rejected`, `failed`), `rosetta.domain_error`, `rosetta.attempts` (after a conflict retry) | Error with the `DomainException.Name`, or the exception |
| `{Projection} {Event}` (`Person PersonRegistered`) | Consumer | `rosetta.projection`, `rosetta.stream`, `rosetta.event`, `rosetta.checkpoint`, `rosetta.outcome` (`skipped`), `rosetta.attempts` (after a conflict retry) | Error when a Handler fails |
| `{Policy} {Event}` (`Voucher ReservationMade`) | Consumer | `rosetta.policy`, `rosetta.stream` (the event's own), `rosetta.event`, `rosetta.outcome` (`handled`, `skipped`, `parked`), `rosetta.attempts` (after a retry) | Error with the exception when the event is parked |
| `{Aggregate} {EventType} publish` (`Person PersonRegistered publish`) | Producer | `rosetta.aggregate`, `rosetta.aggregate.id`, `rosetta.event`, `rosetta.outbox.event.id`, `rosetta.event.case` (the union case, once decoded) | Error with the exception when `PublishAsync` throws, or when the event can't be decoded |

- `{Command}` is the command's record type name; `{Event}` and `{EventType}` are the event's stored name.
- A projection's or a policy's span's parent is the trace stored in the event's metadata (`$traceId`/`$spanId`, which KurrentDB.Client
  writes on an append made inside a trace; taken as sampled, since the client doesn't store the flag), so a trace runs from the request,
  through the command, to every Projection and Policy, across services. A policy's span is current while its
  handlers run, so a traced bus or Aggregate Handler continues it.
- A conflict retried at once ([commands](../concepts/aggregates.md#conflicts),
  [events](../concepts/projections.md#conflicts-are-retried-at-once)) adds the span event `rosetta.conflict.retry` and
  sets `rosetta.attempts` to the attempt that follows (2, 3, …).
- A policy's retry ([Retries and parking](../concepts/policies.md#retries-and-parking)) adds the span event
  `rosetta.policy.retry` and sets `rosetta.attempts` to the attempt that follows.
- The Outbox publisher's span continues the trace of the command that recorded the event (its `TraceParent`), so
  spans of your broker client inside `PublishAsync` join it.

## Metrics

| Instrument | Type | Unit | Tags |
|---|---|---|---|
| `rosetta.commands` | Counter | `{command}` | `rosetta.aggregate`, `rosetta.command`, `rosetta.outcome` |
| `rosetta.command.duration` | Histogram | `s` | `rosetta.aggregate`, `rosetta.command` |
| `rosetta.events.stored` | Counter | `{event}` | `rosetta.aggregate` |
| `rosetta.outbox.events` | Counter | `{event}` | `rosetta.aggregate` |
| `rosetta.outbox.published` | Counter | `{event}` | `rosetta.aggregate`, `rosetta.outcome` (`published`; `failed`: `PublishAsync` threw; `undecodable`: it couldn't be read back as its events union) |
| `rosetta.conflicts.retried` | Counter | `{retry}` | `rosetta.aggregate` (a command) or `rosetta.projection` (an event) |
| `rosetta.projection.events` | Counter | `{event}` | `rosetta.projection`, `rosetta.outcome` (`handled`, `failed`, `skipped`) |
| `rosetta.projection.event.duration` | Histogram | `s` | `rosetta.projection` |
| `rosetta.projection.resubscriptions` | Counter | `{resubscription}` | `rosetta.projection` |
| `rosetta.projection.faults` | Counter | `{fault}` | `rosetta.projection`, `rosetta.state` (`faulted`, `stopped`) |
| `rosetta.projections.unhealthy` | Observable gauge | `{projection}` | `rosetta.projection`, `rosetta.state`; 1 when Faulted or Stopped, else 0 |
| `rosetta.policy.events` | Counter | `{event}` | `rosetta.policy`, `rosetta.outcome` (`handled`; `skipped`: its DU has no case for it; `parked`) |
| `rosetta.policy.event.duration` | Histogram | `s` | `rosetta.policy`; handled events, all their handlers and retries |
| `rosetta.policy.parked` | Counter | `{event}` | `rosetta.policy` |
| `rosetta.policy.resubscriptions` | Counter | `{resubscription}` | `rosetta.policy` |
| `rosetta.policy.faults` | Counter | `{fault}` | `rosetta.policy` |
| `rosetta.policy.replays` | Counter | `{replay}` | `rosetta.policy`, `rosetta.outcome` (`replayed`, `failed`): parked events replayed on start (`ReplayParkedOnStart`) |
| `rosetta.policy.parked_events` | Observable gauge | `{event}` | `rosetta.policy`: the events parked for it in the store now, by any instance, counted from its parked stream every `PolicyRetries.ParkedCountInterval`; alert on > 0 |
| `rosetta.policies.unhealthy` | Observable gauge | `{policy}` | `rosetta.policy`, `rosetta.state`; 1 when Faulted, else 0 |

No tag holds an id, so cardinality stays bounded by the number of Aggregates, commands, Policies and Projections.

## Logs

Through `ILogger`. The Projections log each state change, with the Projection's name and stream:

| Message | Level |
|---|---|
| `STARTED` (from checkpoint n) | Information |
| `RECOVERED` | Information |
| `SKIPPED` an unknown event (with `[<SkipUnknownEvents>]`) | Warning the first time per event type, then Debug |
| `DROPPED` (a failure, or a conflict that outlasted its immediate retries; resubscribing) | Error |
| `FAULTED` (5 failures in a row) | Critical, once |
| `STOPPED` (an unknown event, or a permanent startup error) | Critical |
| `CANCELED` (the application stopped) | Information |
| `Custom projection {Name} CREATED` / `UPDATED: {reason}` / `RELINKED: …` / `DELETED, with {Stream}: …` / `is up to date` | Information |
| `Custom projection {Name} UPDATED without comparing, …` | Warning |
| `The custom projections this application created before couldn't be checked for deletion; …` | Warning |
| `Projection {Name} is REBUILT: {reason}. …` (its `cp-` stream was relinked or replaced) | Warning |

The Policies log, with the policy's name and stream:

| Message | Level |
|---|---|
| `CREATED its persistent subscription group {Group} on {Stream}, from event {StartFrom}` | Information |
| `REPLAYED its parked events (group {Group} on {Stream}): {Replayed} replayed, {ParkedAgain} parked again` (`ReplayParkedOnStart`) | Information |
| `couldn't finish replaying its parked events (…); it subscribes anyway` | Warning, with the exception |
| `STARTED on stream {Stream} (group {Group})` | Information |
| `RECOVERED: it's subscribed again` | Information |
| `HANDLED {EventType} {EventId} (event {EventNumber} of stream {EventStream})` | Debug |
| `{Handler} FAILED on {EventType} {EventId} (…), attempt {Attempt} of {Attempts}. Retrying in {Delay}, from the first handler.` | Warning, with the exception |
| `PARKED {EventType} {EventId} (…): {Handler} failed on it {Attempts} times` / `…: it can't be read as {EventsType}` | Error, with the exception |
| `SKIPPED {EventType} {EventId} …: {EventsType} has no case for it` | Warning the first time per event type, then Debug |
| `DROPPED. Subscribing again in {Delay} (failure {Failures} in a row)` | Error |
| `FAULTED: its subscription dropped {Failures} times in a row` (5 drops in a row) | Critical, once |
| `STOPPED: the application is stopping` | Information |

The Outbox logs a Warning once when RavenDB's licence refuses its Document Expiration frequency. Its publisher logs:

| Message | Level |
|---|---|
| `The outbox {Collection} is published by this instance ({Owner}).` / `… by another instance: this one ({Owner}) waits to take over.` | Information |
| `The outbox {Collection} FAILED to publish. Retrying in {Delay} …` | Error |
| `The outbox {Collection} FAILED to publish {Failures} times in a row. …` (the 5th) | Critical |
| `The outbox {Collection} cannot decode {EventType} as {EventsUnionClrType}: {Reason}. Retrying in {Delay} …` | Error |
| `The outbox {Collection} cannot decode {EventType} as {EventsUnionClrType}: {Reason} ({Failures} times in a row). …` (the 5th) | Critical |
| `The outbox {Collection} RECOVERED: it publishes again.` | Information |

The KurrentDB Aggregate repository logs a Warning when a [snapshot](../concepts/aggregates.md#snapshots) couldn't be
written.

## Health check

`rosetta-projections` (`AddRosettaProjections`): Healthy when every Projection runs, Degraded while one starts or
retries, the failure status (Unhealthy) when one is Faulted or Stopped. Its data has, per Projection: `state`,
`stream`, `checkpoint`, `consecutiveFailures`, `lastError`, `since`.

`rosetta-policies` (`AddRosettaPolicies`): Healthy when every Policy runs, Degraded while one starts or subscribes
again, the failure status (Unhealthy) when one is Faulted. Parked events don't change it. Its data has, per Policy:
`state`, `stream`, `group`, `consecutiveFailures`, `lastError`, `parked`, `since`.
