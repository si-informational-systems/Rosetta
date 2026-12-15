---
title: Configuration reference
description: Every configuration key Rosetta reads, with defaults, and every default it applies.
---

# Configuration reference

## Keys

| Key | Required | Default | |
|---|---|---|---|
| `KurrentDB:ConnectionString` | with KurrentDB | — | `kurrentdb://host:2113?tls=false`; also used for the HTTP API and the Policies' persistent subscriptions |
| `KurrentDB:CustomProjectionsOwner` | no | the host's `ApplicationName`, else the entry assembly's name | whose [Custom Projections](../concepts/custom-projections.md#which-projections-an-application-owns) these are: only its own are deleted |
| `RavenDB:Urls` | with RavenDB | — | `;`-separated |
| `RavenDB:DatabaseName` | with RavenDB | — | created when missing |
| `RavenDB:CertificatePath` | no | — | a PKCS#12 client certificate |
| `RavenDB:CertificatePassword` | no | — | |
| `MongoDB:ConnectionString` | with MongoDB, or `Host` | — | replaces `Host`, `Port`, `Username`, `Password`, `AuthSource` |
| `MongoDB:Host` | with MongoDB, or `ConnectionString` | — | |
| `MongoDB:Port` | no | MongoDB's | |
| `MongoDB:Username`, `MongoDB:Password` | no | — | applied when both are set; escaped |
| `MongoDB:AuthSource` | no | — | |
| `MongoDB:DatabaseName` | with MongoDB | the connection string's path | |
| `PostgreSQL:ConnectionString` | with PostgreSQL | — | Npgsql format |
| `PostgreSQL:Schema` | no | `public` | for read model and Aggregate state tables without `[<Table(Schema = …)>]` |
| `Outbox:CollectionName` | no | `Outbox` | in PostgreSQL, the table `rosetta.{snake_case}` |
| `Outbox:EventTTLMinutes` | no | kept until deleted | positive number |
| `Outbox:ExpirationFrequencyMinutes` | no | `2160` (36 h) | RavenDB and PostgreSQL |
| `Outbox:PublishBatchSize` | no | `100` | with a publisher; a positive whole number |
| `Outbox:PublishPollIntervalMilliseconds` | no | `1000` | with a publisher; a positive whole number |

## Defaults in code

| What | Value | Change it |
|---|---|---|
| A command's conflict retries (`ConcurrencyException`) | 3 at once, each after a random 1 to 50 ms | per handler: `do base.ConflictRetries <- …` in its constructor (`ConflictRetries.None` = off) |
| An event's conflict retries (`ConcurrencyException`, a store's write conflict or deadlock) | 3 at once, each after a random 1 to 50 ms, before the backoff | every Projection: register a `ConflictRetries` (`ConflictRetries.None` = off) |
| Projection resubscription backoff | 1, 2, 4, 8, 16, then 30 s | register a `ProjectionRetries` before `UseProjectionsWith` |
| Failures in a row before Faulted | 5 | `ProjectionRetries.FailuresBeforeFaulted` |
| A Policy's event retries (one of its handlers threw; every handler runs again), before it's parked | 3, after 1, 2 and 4 s | register a `PolicyRetries` before `UsePolicies` (`Retries`, `InitialDelay`, `MaxDelay`) |
| Policy resubscription backoff | 1, 2, 4, 8, 16, then 30 s; Faulted from the 5th drop in a row | `PolicyRetries.InitialDelay`, `MaxDelay`, `FailuresBeforeFaulted` |
| How often a Policy counts its parked events (`rosetta.policy.parked_events`) | 15 s | `PolicyRetries.ParkedCountInterval` |
| A Policy's persistent subscription group, when Rosetta creates it | from the stream's end (fixed), links resolved, `checkPointLowerBound` 1, KurrentDB's defaults otherwise (message timeout 30 s, 10 retries, round robin) | in KurrentDB, once it exists |
| Events a Policy holds at a time | 1 | — |
| A Policy's parked events replayed when the application starts | no | `[<ReactsTo("…", ReplayParkedOnStart = true)>]` |
| PostgreSQL preparation retries (database booting) | 1, 2, 4, 8, 16, 30 s (about a minute) | — |
| Store retries outside a Projection's transaction | RavenDB 3 × 100 ms, MongoDB 3 × 50 ms, PostgreSQL 3 × 100 ms, on transient errors | — |
| MongoDB commit retries | 3 attempts on `UnknownTransactionCommitResult` | — |
| RavenDB rebuild (delete by query) timeout | 5 min | — |
| KurrentDB HTTP API timeout (Custom Projection definitions and deletions) | 10 s | — |
| Outbox publisher lease | 30 s, renewed before every batch; others check every 15 s | `OutboxOptions.PublishLeaseDuration` |
| Outbox publisher retries | 1, 2, 4, 8, 16, then 30 s; Critical at the 5th failure in a row | — |
| Health check name | `rosetta-projections`, `rosetta-policies` | `AddRosettaProjections(name, tags)`, `AddRosettaPolicies(name, tags)` |
| Option format written in events | `Plain` (the value or `null`) | `EventEncoding.WriteOptionsAs <- OptionFormat.Newtonsoft` |

## Names Rosetta derives

| Name | From | Example |
|---|---|---|
| Aggregate name | Aggregate type name without "Aggregate" | `PersonAggregate` → `Person` |
| Missing-Aggregate error | `{Aggregate}DoesNotExist` | `PersonDoesNotExist` |
| KurrentDB stream | the Aggregate's `Id` | `People-1` |
| State-based collection (MongoDB) | pluralized state type name | `PersonAggregateState` → `PersonAggregateStates` |
| State-based table (PostgreSQL) | snake_case plural of the state type, or `[<Table>]` | `PersonAggregateState` → `person_aggregate_states` |
| Projection name | Projection type name without "Projection" | `PersonProjection` → `Person` |
| Checkpoint id | `Checkpoints-{Projection}` | `Checkpoints-Person` |
| Policy name | Policy type name without "Policy" | `VoucherPolicy` → `Voucher` |
| Policy's persistent subscription group | the Policy's name, or `[<ReactsTo(…, Group = "…")>]` | `Voucher` on `$ce-Reservations` |
| Policy's parked events | KurrentDB's `$persistentsubscription-{Stream}::{Group}-parked` | `$persistentsubscription-$ce-Reservations::Voucher-parked` |
| Document read model collection (MongoDB) | pluralized type name | `Person` → `People` |
| PostgreSQL table | snake_case plural of the type, or `[<Table>]` | `AreaHour` → `area_hours` |
| PostgreSQL column | snake_case of the field, or `[<Column>]` | `SessionDate` → `session_date` |
| PostgreSQL checkpoints | `rosetta.checkpoints` | |
| PostgreSQL Outbox | `rosetta.` + snake_case of `Outbox:CollectionName` | `Outbox` → `rosetta.outbox` |
| Outbox publisher's lease | RavenDB `OutboxLeases/{CollectionName}`; MongoDB collection `OutboxLeases`, `_id` = `CollectionName`; PostgreSQL a row of `rosetta.outbox_leases` | `OutboxLeases/Outbox` |
| Snapshot stream (`[<Snapshot>]`) | `RosettaSnapshots-` + the Aggregate's `Id` | `RosettaSnapshots-People-1` |
| Custom Projections an application defined | `RosettaCustomProjections-` + `KurrentDB:CustomProjectionsOwner` or the application's name | `RosettaCustomProjections-People.Projections` |
| Custom Projection in KurrentDB | stream without `cp-` + `CustomProjection` | `cp-Totals` → `TotalsCustomProjection` |
| Stream constant for a Custom Projection | `{Aggregate}Stream` | `PersonStream` |
