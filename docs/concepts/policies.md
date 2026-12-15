---
title: Policies
description: Reacting to stored events with commands, through KurrentDB persistent subscriptions, in the domain service.
---

# Policies

A **Policy** reacts to the events of a stream: when a reservation is made for a group, issue a voucher. It's declared
like a [Projection](projections.md), with **Policy Handlers** that do the reacting, but it has no read model and no
store of its own: it lives in the domain service, next to the Aggregates whose commands its handlers send.

```fsharp
open System.Collections.Generic
open Rebus.Bus
open Rebus.Messages
open SI.Rosetta.Policies

[<ReactsTo("$ce-Reservations")>]
type VoucherPolicy() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>

and VoucherPolicyHandler(bus: IBus, settings: VoucherSettings) =
    let VoucherOf (reservation: string) = reservation.Replace("Reservations-", "Vouchers-")

    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(event, origin) =
            task {
                match event with
                | ReservationEvents.Made made when made.Guests >= settings.MinimumGuests ->
                    let headers = Dictionary<string, string>()
                    // The same id every time the event is handled again: the receiving end dedupes on it
                    headers.[Headers.MessageId] <- string (origin.CommandId(VoucherOf made.Id))
                    do! bus.SendLocal(VoucherCommands.Issue { Id = VoucherOf made.Id; Reservation = made.Id; Email = made.Email }, headers)
                | _ -> ()
            }
```

```fsharp
// The domain service: the Aggregates, and the Policies next to them
builder.UseAggregatesWith<SI.Rosetta.Aggregates.HostBuilder.KurrentDB, RavenDB>(typeof<ReservationAggregateHandler>.Assembly) |> ignore
builder.UsePolicies<SI.Rosetta.Policies.HostBuilder.KurrentDB>(typeof<VoucherPolicy>.Assembly) |> ignore
```

## The pieces

| | |
|---|---|
| `Policy<'TEvents>` | The Policy type. Only a declaration: Rosetta reads its attribute and interfaces, and never creates it. |
| `[<ReactsTo("…")>]` | The stream it reacts to: a category stream (`$ce-Reservations`), a [Custom Projection](custom-projections.md)'s `cp-` stream, or any other. `Group = "…"` names its persistent subscription group, which is the Policy's name otherwise. `ReplayParkedOnStart = true` replays its parked events when the application starts (see [Handling events again](#handling-events-again)). |
| `IAmHandledBy<'THandler, 'TEvents>` | One per handler, in the order they run. `'TEvents` must be the Policy's own DU: another doesn't compile (FS0366 "No implementation was given for 'abstract IPolicyOf.EventsType…'"). A Policy without one fails at registration. |
| `IPolicyHandler<'TEvents>` | A handler: `Handle(event, origin)` does the whole reaction (sends a command to a bus, runs it on an Aggregate Handler, calls a service). Resolved from DI for each event, as a transient, so each takes whatever services it needs. |
| `PolicyOrigin` | What the handler is handed with the event: `Policy`, `Handler`, and the event's `EventType`, `EventId`, `Stream` and `Position`. `CommandId(key)` gives the command it sends about key (the Aggregate it goes to, or what it's about) an id that's the same every time the event is handled again; `CommandId(index)`, the command at that index, only when the event alone decides the commands. |

The **Policy's name** is its type name without "Policy" (`VoucherPolicy` → `Voucher`). It names its group, its logs,
traces and metrics, and its entry in the health check data. `SI.Rosetta.Policies` depends only on `SI.Rosetta.Common`:
a Policy needs neither the Aggregates' package nor the Projections'.

!!! note "Two `IAmHandledBy`s"
    `SI.Rosetta.Policies.IAmHandledBy` has the name of `SI.Rosetta.Projections.IAmHandledBy`, so Policies read like
    Projections. Their other types have names of their own. In a file that opens both namespaces, F# takes the one opened
    last, so a Projection or a Policy declared there with the other one's doesn't compile, at that line: FS0001
    "The type '{Handler}' is not compatible with the type 'IPolicyHandler<'a>'" (or `'IProjectionHandler<'a>'`), or, for
    a handler that implements both, FS0366 "No implementation was given for 'abstract IPolicyOf.EventsType…'". They
    can't be mixed up silently. Keep Policies and Projections in files of their own (they're usually in projects of
    their own), or qualify it.

## Why not a Projection

A [Projection](projections.md) Handler can send a command too, and that's how policies were written before. But a
Policy isn't a Projection:

- **It has nothing to write.** A Projection's work is its read models, committed with its checkpoint in one
  transaction per event. A Policy's work is commands: in a Projection it would need a read model store and a checkpoint
  only to remember where it is, and its commands would run inside a transaction they aren't part of.
- **It doesn't replay history.** A Projection is rebuilt by projecting its stream again from the start. Replaying a
  Policy would send every command again, from years of events. A Policy reacts from the moment it's added.
- **A failing event doesn't stop it.** A Projection retries a failing event until it succeeds, holding up every event
  after it, because its read models must apply them in order. A Policy parks the event and goes on: one guest's
  voucher that can't be issued mustn't hold up everyone else's.
- **It scales out.** A Projection is a single consumer of its checkpoint. A Policy's persistent subscription group is
  shared by every instance of the domain service, and KurrentDB hands each event to one of them.

## The persistent subscription

Each Policy reads its stream through a KurrentDB **persistent subscription group**: KurrentDB keeps the group's
position, so Rosetta writes no checkpoint. An event that isn't acknowledged, because the application stopped or crashed
while its handlers ran, is delivered again: to this instance when it subscribes again, or to another one. An event is
acknowledged once **all its handlers have returned**.

Rosetta creates the group the first time the Policy starts, named after the Policy (or its `Group`), with:

| Setting | Value | Why |
|---|---|---|
| start | after the stream's last event when it's created (its start when it has none) | Policies start greenfield, below. The position is fixed in the group: one told to start from "the end" would look for it again each time KurrentDB restarted it before its first checkpoint, and miss the events stored meanwhile |
| `resolveLinkTos` | `true` | a `$ce-` or `cp-` stream holds links: the handlers get the events they point to |
| `checkPointLowerBound` | `1` | KurrentDB may write the group's checkpoint after any event, so as few as possible come again after it restarts |
| everything else | KurrentDB's defaults | a message timeout of 30 s; 10 retries on KurrentDB's side (an event whose consumer disconnected or timed out) before it parks it itself; round robin among consumers |

- **One event at a time.** Each instance holds one event (a buffer of 1): KurrentDB sends the next once the Policy has
  acknowledged or parked it.
- **Several instances share the group**, and KurrentDB hands each event to one of them. Scale a Policy by running more
  instances of its service.
- **A group belongs to its stream and its name.** Two applications with a Policy of the same name on the same stream
  share one group, and each reacts to only some of its events: give one a `Group` of its own. Two Policies of one
  application in the same group of a stream fail at registration.
- **Rosetta never changes an existing group.** A renamed Policy gets a new group, from the stream's end: keep the old
  one with `[<ReactsTo("…", Group = "OldName")>]`, or delete the old group in KurrentDB.
- `$ce-` streams need KurrentDB's projections on (`$by_category`), as for the [Projections](projections.md).

### Greenfield

A Policy reacts to the events stored **once its group exists**, which is when it first starts: deploying a new Policy
doesn't react to the history before it. That's on purpose: history isn't a Policy's job. When past events do call for
its reaction, send the commands once, from a migration or a script, or start its group earlier (see
[Handling events again](#handling-events-again)). Events stored while no instance of the new version has started yet (a
rolling deployment) are part of that history.

## Handlers

The handler does the whole reaction: it matches the event, and sends a command to the bus (above), runs one in this
process, or calls a service. Each is resolved from DI for each event, in a scope of its own, as a transient: it takes
whatever services it needs, scoped ones too. Registration registers it; register its dependencies.

Running the command in this process, on its Aggregate Handler, without a bus:

```fsharp
and VoucherPolicyHandler(vouchers: IVoucherAggregateHandler, settings: VoucherSettings) =
    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(event, _origin) =
            task {
                match event with
                | ReservationEvents.Made made when made.Guests >= settings.MinimumGuests ->
                    try
                        do! vouchers.ExecuteAsync(VoucherCommands.Issue { Id = VoucherOf made.Id; Reservation = made.Id; Email = made.Email })
                    // A rule said no: an outcome to log, not a failure to retry
                    with :? DomainException -> ()
                | _ -> ()
            }
```

The Aggregate Handler is a fresh one for every event, as the Policy Handler is. A `ConcurrencyException` that outlasted
its [immediate retries](aggregates.md#conflicts) reaches the Policy, which retries the event, as any failure.

- **Several handlers** run one at a time, in the order the Policy declares them, each with its own `origin` (its
  `Handler` differs, and so do the `CommandId`s it gives).
- The Policy's span is `Activity.Current` while the handlers run: a traced bus or Aggregate Handler continues it, so one
  trace runs from the request, through the event, to the commands the handlers send (see
  [Observability](observability.md)).
- `origin` says which event the handler is handling: log it, put it in the messages' headers, or derive ids from it.

## Retries and parking

When a handler throws, the event is handled again **by every handler, from the first**, each a new one (a DI scope of
its own for each attempt), after **1, 2 and 4 s**. So a handler before the one that failed runs again: every handler
must be idempotent (below). When the retries run out, the event is **parked**: KurrentDB moves it to the group's parked
messages, Rosetta logs it as an Error with the exception and counts it, and the Policy goes on with the next event.

- An event that can't be read (its data doesn't fit its record, or an upcaster threw) is parked at once: reading it
  again would fail the same way.
- When the application stops while an event is retried, the event stays unacknowledged, and comes again.
- Keep the retries well under the group's message timeout (30 s): an event held longer is sent again by KurrentDB
  meanwhile, and handled twice.
- To change them, register your own `PolicyRetries` before `UsePolicies`:

```fsharp
// Parked at the first failure; PolicyRetries.Default's other values
services.AddSingleton<PolicyRetries>({ PolicyRetries.Default with Retries = 0 }) |> ignore
```

### Handling events again

A parked event is kept in the group's parked stream (`$persistentsubscription-{stream}::{group}-parked`, links to the
events) until it's replayed. Once its cause is fixed (a deployment, a service back up):

- **Let the Policy replay them when it starts**: with `[<ReactsTo("…", ReplayParkedOnStart = true)>]`, each time the
  application starts, before it subscribes (not when its subscription drops and subscribes again), Rosetta reads the
  parked stream up to its last event and hands each event to the handlers, as a delivered one (retried, then parked
  again when it still fails). The parked stream's start moves past an event only once it's handled, or parked anew (a
  link appended, as KurrentDB parks one), so a crash, or KurrentDB restarting, during the replay loses none: at worst
  one is handled again. Deploying a fix restarts the application, so this covers the common case without anyone
  pressing a button. A bug that's still there parks the events again; a failed handler that depended on something down
  at the time (a service, a broker) gets another chance at every start. It logs `REPLAYED its parked events (…,
  {Replayed} replayed, {ParkedAgain} parked again)`, counts `rosetta.policy.replays`, and when the replay fails, logs a
  Warning and subscribes anyway: the events it didn't get to stay parked. With several instances starting together,
  each replays, so an event may be handled twice, and parked twice when it still fails: the handlers are idempotent
  anyway (below).
- **Not KurrentDB's *Replay Parked Messages*** (its UI, or `ReplayParkedMessagesToStreamAsync`): KurrentDB empties the
  parked stream as the replay starts and holds the events in memory until they're acknowledged, so a KurrentDB restart
  in between loses them.
- **Handle a range of events again** (a bug that made the handlers do nothing): stop the Policy's instances, delete its
  group in KurrentDB, create it again starting from the first event to handle (`CreateToStreamAsync(stream, group,
  PersistentSubscriptionSettings(resolveLinkTos = true, startFrom = StreamPosition(n)))`, or the UI's *Start From*),
  then start them: Rosetta uses the group it finds. Updating an existing group's start doesn't move it: its checkpoint
  wins. Every event from there is handled again, so this too relies on idempotent handlers.

## Unknown events

An event the Policy's DU has no case for is **acknowledged and skipped**, logged as a Warning the first time per event
type and then as Debug, and counted as `skipped`: as a Projection marked
[`[<SkipUnknownEvents>]`](projections.md#the-pieces) does. A Projection stops on one by default because its read models
must apply every event; a Policy reacts to a few events of its stream and lets the others pass anyway, and an event it
has no case for is one it has no reaction for.

## Ordering

A Policy handles one event at a time, in the order its subscription delivers them. That order isn't strict:

- **a parked event is passed by the ones after it**, and comes again when it's replayed, long after;
- an event KurrentDB sends again (after a restart, a dropped connection or a timeout) comes after the ones that
  followed it;
- with several instances, events of the stream are handled side by side.

So **a handler mustn't depend on order.** Decide from the event, and let the Aggregates' rules settle the rest: a
`Revoke` for a voucher that isn't issued yet is a named business error or a no-op, not a corrupted state.

## Idempotent handlers

Delivery is **at least once**. An event is handled again when one of its handlers failed (every handler runs again,
from the first), when the application stops before acknowledging it, when KurrentDB restarts before writing the group's
checkpoint, when its retries outlast the message timeout, and when it's replayed (twice, when several instances replay
the parked events on start, or when the application stops during the replay). So:

- **A handler does the same for the same event**: it decides from the event, not from when it runs.
- **Every command it sends is idempotent**, as every Aggregate command already is: a repeat changes nothing.
- **Ids come from the event**: a command that creates an Aggregate names its id after the event (`Vouchers-42` for
  `Reservations-42`), so a repeat finds it created; a message gets `origin.CommandId key` as its id (key: the
  Aggregate it goes to), so the bus or the receiving end dedupes it. Not `CommandId index` when the commands come from a
  query (a read model's list): the list can differ on the next delivery, and the same index name another command.
- **Other effects** (a mail, an HTTP call) check whether they were done, or are made harmless to repeat.

## At runtime

- Policies run in a `BackgroundService`. **Starting fails** when a handler can't be created from DI (a dependency that
  isn't registered): every event would be parked otherwise.
- When the subscription drops (KurrentDB unavailable, its group deleted), the Policy subscribes again after **1, 2, 4,
  8, 16 s, then 30 s**, for as long as it takes; the other Policies keep running. A group deleted meanwhile is created
  again, from the stream's end.
- After **5 drops in a row** without subscribing in between, it's **Faulted**: logged as Critical once and reported
  Unhealthy, and it keeps retrying every 30 s. Once it subscribes again, it logs that it recovered.
- A failing event doesn't change its state: it's retried, then parked.

| State | Means | Health |
|---|---|---|
| Starting | not subscribed yet | Degraded |
| Running | subscribed, handling its events | Healthy |
| Retrying | its subscription dropped; subscribing again | Degraded |
| Faulted | 5 drops in a row; still retrying every 30 s | Unhealthy |

```fsharp
builder.Services.AddHealthChecks().AddRosettaPolicies() |> ignore   // "rosetta-policies"
```

Its data has each Policy's state, stream, group, drops in a row, last error, parked events and since when. Parked
events don't change the health: alert on the gauge `rosetta.policy.parked_events` (what's parked for each Policy now,
by any instance, counted from its parked stream every `PolicyRetries.ParkedCountInterval`, 15 s: it stays above 0 until
they're replayed), and on the gauge `rosetta.policies.unhealthy` (1 for each Faulted Policy). Not on KurrentDB's own
count of the group's parked messages: it's kept in memory from what KurrentDB parks and removes itself, so it doesn't
see Rosetta's replay take them out. See [Telemetry](../reference/telemetry.md).

The logs, with the Policy's name: Information when it creates its group (with the position it starts from), has
replayed its parked events on start (how many, and how many were parked again), starts and stops; a Warning when that
replay fails; a Warning for each failed attempt (the handler, the event's type and id, the exception); an Error when an event is
parked; Debug for each event handled.

## Testing

`SI.Rosetta.Policies.TestKit` hands a Policy's handlers events in memory, and the test checks the services it gave
them (a fake bus): see [Testing](testing.md#policies).

## Registration

`UsePolicies<KurrentDB>` takes an assembly (every Policy and Policy Handler in it) or a function that names the
Policies, on `IHostApplicationBuilder`, `IHostBuilder` and `IServiceCollection` (`AddPolicies`): see
[Registration](registration.md#policies).
