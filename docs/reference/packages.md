---
title: Packages
description: Every SI.Rosetta package, what it contains and what it depends on.
---

# Packages

All packages target `net11.0` and share one version (1.42 at the time of writing). FSharp.Core comes from the SDK.

```mermaid
graph TD
    Common[SI.Rosetta.Common]
    Ser[Serialization] --> Common
    Agg[Aggregates] --> Common
    Proj[Projections] --> Common
    Pol[Policies] --> Common
    PK[Persistence.KurrentDB]
    PR[Persistence.RavenDB]
    PM[Persistence.MongoDB]
    PP[Persistence.PostgreSQL] --> Common
    AK[Aggregates.KurrentDB] --> Agg & PK & Ser
    AR[Aggregates.RavenDB] --> Agg & PR
    AM[Aggregates.MongoDB] --> Agg & PM
    AP[Aggregates.PostgreSQL] --> Agg & PP
    AH[Aggregates.HostBuilder] --> AK & AR & AM & AP
    PJK[Projections.KurrentDB] --> Proj & PK & Ser
    PJR[Projections.RavenDB] --> Proj & PR
    PJM[Projections.MongoDB] --> Proj & PM
    PJP[Projections.PostgreSQL] --> Proj & PP
    PH[Projections.HostBuilder] --> PJK & PJR & PJM & PJP
    PolK[Policies.KurrentDB] --> Pol & PK & Ser
    PolH[Policies.HostBuilder] --> PolK
```

| Package | Contains | Depends on |
|---|---|---|
| `SI.Rosetta.Common` | `IAggregateCommands`, `IAggregateEvents`, `ICustomProjectionEvents`; `[<EventType>]`; `IEventUpcaster`, `StoredEvent`, `UnknownEventException`; `EventEncoding`, `OptionFormat`; `ConcurrencyException`, `ConflictRetries`, `ExceptionCauses`; `RosettaTelemetry`; `PluralizeName`, `TypeKeys`, `DeclaredInterfaces` | FSharp.SystemTextJson 1.4, Pluralize.NET |
| `SI.Rosetta.Serialization` | `KurrentDBSerialization`: events as KurrentDB `EventData` and back, through upcasters | Common, KurrentDB.Client 1.6 |
| `SI.Rosetta.Aggregates` | `AggregateState`, `Aggregate`, `AggregateHandler`, repository interfaces, `DomainException`, `[<Snapshot>]`, the Outbox types (`OutboxOptions`, `OutboxEvent`, `IOutbox`, `IOutboxPublisher`, `OutboxPublication`, `OutboxDecodeError`, `IOutboxRelayStore`) | Common |
| `SI.Rosetta.Persistence.KurrentDB` | `KurrentDBFactory`, `KurrentDBServices.AddKurrentDBClients` (the `KurrentDBClient`, projection management and persistent subscriptions clients) | KurrentDB.Client |
| `SI.Rosetta.Persistence.RavenDB` | `RavenConfig`, `RavenDocumentStoreFactory` | RavenDB.Client 7.2 |
| `SI.Rosetta.Persistence.MongoDB` | `MongoConfig`, `MongoClientFactory`, `MongoConventions`, the F# BSON serializers | MongoDB.Driver 3 |
| `SI.Rosetta.Persistence.PostgreSQL` | `PostgreSqlConfig`, `PostgreSqlDatabase`; the table mapping shared by read models and Aggregate states (internal) | Common, Npgsql 10 |
| `SI.Rosetta.Aggregates.KurrentDB` | `KurrentDBAggregateRepository`, with snapshots | Aggregates, Persistence.KurrentDB, Serialization |
| `SI.Rosetta.Aggregates.RavenDB` | `RavenDBAggregateRepository`, `RavenDBOutbox`, `RavenDBOutboxEvent` | Aggregates, Persistence.RavenDB |
| `SI.Rosetta.Aggregates.MongoDB` | `MongoDBAggregateRepository`, `MongoDBOutbox`, `MongoDBOutboxEvent` | Aggregates, Persistence.MongoDB |
| `SI.Rosetta.Aggregates.PostgreSQL` | `PostgreSqlAggregateRepository`, `PostgreSqlOutbox` | Aggregates, Persistence.PostgreSQL |
| `SI.Rosetta.Aggregates.HostBuilder` | `UseAggregatesWith…`, `UseOutboxWith`, `UseOutboxPublisher` and the hosted service that publishes the Outbox, the store markers | all Aggregates and Persistence packages above |
| `SI.Rosetta.Projections` | `Projection`, the attributes, `IAmHandledBy`, `IProjectInto`, `IProjectionsStore`/`INoSqlStore`/`ISqlStore`, checkpoints, transactions, `ProjectionsFactory`, `ISubscriptionHistory` | Common, Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Logging.Abstractions |
| `SI.Rosetta.Projections.KurrentDB` | subscriptions, `ProjectionStatuses`, `ProjectionRetries`, Custom Projection generation, deployment, relinking and deletion | Projections, Persistence.KurrentDB, Serialization |
| `SI.Rosetta.Projections.RavenDB` | `RavenDbProjectionsStore`, its checkpoint store and unit of work | Projections, Persistence.RavenDB |
| `SI.Rosetta.Projections.MongoDB` | `MongoDbProjectionsStore`, its checkpoint store and unit of work | Projections, Persistence.MongoDB |
| `SI.Rosetta.Projections.PostgreSQL` | `PostgreSqlStore`, its checkpoint store and unit of work, `ReadModelTableException` | Projections, Persistence.PostgreSQL |
| `SI.Rosetta.Projections.HostBuilder` | `UseProjectionsWith…`, the hosted service, `AddRosettaProjections` health check, the store markers | all Projections and Persistence packages above, HealthChecks |
| `SI.Rosetta.Policies` | `Policy`, `[<ReactsTo>]`, `IAmHandledBy`, `IPolicyHandler<_>`, `PolicyOrigin`, `PolicyRetries`, `PolicyStatuses`, the runner over an abstract subscription | Common, Microsoft.Extensions.DependencyInjection |
| `SI.Rosetta.Policies.KurrentDB` | `KurrentDBPolicySubscription`: a policy's persistent subscription group, created from the stream's end | Policies, Persistence.KurrentDB, Serialization |
| `SI.Rosetta.Policies.HostBuilder` | `UsePolicies`, `AddPolicies`, the hosted service, `AddRosettaPolicies` health check, the `KurrentDB` marker | Policies, Policies.KurrentDB, Persistence.KurrentDB, HealthChecks; no Aggregates or Projections |
| `SI.Rosetta.Aggregates.TestKit` | `TestKitBase<'THandler>`, `TestKitAggregateRepository` | Aggregates, ObjectComparer, Upcasting, xunit.v3.assert |
| `SI.Rosetta.Projections.TestKit` | `TestKitBase<'TProjection, 'THandler, 'TEvents>`, `TestKitProjectionStore` | Projections, ObjectComparer, Upcasting, xunit.v3.assert |
| `SI.Rosetta.Policies.TestKit` | `TestKitBase<'TPolicy, 'THandler, 'TEvents>` | Policies, ObjectComparer, xunit.v3.assert |
| `SI.Rosetta.TestKit.Upcasting` | `UpcastingTestKitBase<'TEvents>` | Common, ObjectComparer, xunit.v3.assert |
| `SI.Rosetta.TestKit.ObjectComparer` | `ObjectComparer.DeepCompare` | — |

Every package includes its XML documentation and a symbols package (`.snupkg`).
