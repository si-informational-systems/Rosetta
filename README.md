# 🚀 Rosetta Framework

**Domain-Driven Design, Event Sourcing, and Projections for .NET & F# — with KurrentDB, RavenDB, MongoDB, PostgreSQL, and modern HostBuilder integration.**

[![CI](https://github.com/si-informational-systems/Rosetta/actions/workflows/ci.yml/badge.svg)](https://github.com/si-informational-systems/Rosetta/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-11-blueviolet)
![F#](https://img.shields.io/badge/F%23-functional-blue)
![Event Sourcing](https://img.shields.io/badge/Event%20Sourcing-Enabled-brightgreen)
![KurrentDB](https://img.shields.io/badge/KurrentDB-Integrated-orange)
![RavenDB](https://img.shields.io/badge/RavenDB-Integrated-red)
![MongoDB](https://img.shields.io/badge/MongoDB-Integrated-green)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-Integrated-336791)
[![Docs](https://img.shields.io/badge/docs-si--informational--systems.github.io%2FRosetta-indigo)](https://si-informational-systems.github.io/Rosetta/)

📖 **Documentation: [si-informational-systems.github.io/Rosetta](https://si-informational-systems.github.io/Rosetta/)** — guides, recipes, troubleshooting and the API reference. For AI agents: [`llms-full.txt`](https://si-informational-systems.github.io/Rosetta/llms-full.txt), the whole documentation in one file.

---

## ✨ Overview

**Rosetta** is an opinionated framework for building Event-Sourced, Domain-Driven services in .NET. Commands and Events are **F# Discriminated Unions**, so the compiler checks that every one of them is handled.

- 🧩 **Aggregates and Domain Events**: expressive, testable domain logic, with idempotency and optimistic concurrency built in.
- ⚡ **Event Sourcing** with KurrentDB, with opt-in snapshots for long-lived Aggregates.
- 🗄️ **State-based Aggregates** persisted in RavenDB, MongoDB or your own PostgreSQL tables when Event Sourcing isn't needed, or both styles in one service.
- 📤 **Outbox**: the PublishedEvents of every stored Aggregate, recorded with its state (in one transaction where the stores allow it), and published to your broker by your `IOutboxPublisher`: in order, at least once, from one instance at a time.
- 🔔 **Policies** that react to stored events, in the domain service: declared like Projections, their Policy Handlers send commands to a bus or run them on the Aggregates. KurrentDB persistent subscriptions from the moment a policy is added; a failing event is retried and then parked, never holding up the next.
- 📊 **Projections** from KurrentDB into documents (RavenDB, MongoDB), rows of your own **PostgreSQL** tables, or both in one app, through the same typed store-load-delete by key. Each event is one transaction with its checkpoint, so a retried event is projected once.
- 🔀 **Custom (cross-Aggregate) Projections**, deployed to KurrentDB for you: relinked from the start when they change, deleted when the code drops them, and the Projections reading them rebuilt.
- 🔁 **Event evolution**: upcasters rename events and fields as they're read; an unknown event stops a Projection with a clear error, or is skipped.
- 🏗️ **Host extensions**: one line registers everything on `IHostBuilder`, `IHostApplicationBuilder` (`Host.CreateApplicationBuilder`, `WebApplication.CreateBuilder`) or a plain `IServiceCollection`, from F# or C#.
- 📈 **OpenTelemetry-ready**: traces and metrics, with one trace from a request to every read model it updates.
- 🧪 **TestKits** for BDD tests of Aggregates, Policies, Projections and upcasters, in memory.

---

## 🏗️ Architecture

```mermaid
graph TD
    A[Client/API] -->|Command| B[Aggregate Handler]
    B -->|Event| C[KurrentDB]
    B -->|AggregateState| G[RavenDB / MongoDB / PostgreSQL]
    B -->|PublishedEvents| H[Outbox: RavenDB / MongoDB / PostgreSQL]
    H -->|IOutboxPublisher| I[Message broker]
    C -->|Event, persistent subscription| P[Policies]
    P -->|Commands, from its Policy Handlers| B
    C -->|Event| D[Projection Handler/s]
    D -->|Read Model| E[RavenDB / MongoDB / PostgreSQL]
    E -->|Query| F[Client/API]
```

---

## 🚦 Quick Start

### 1. Install NuGet Packages

Rosetta targets **.NET 11**.

```shell
# Aggregates (registers the KurrentDB, RavenDB, MongoDB and PostgreSQL repositories)
dotnet add package SI.Rosetta.Aggregates.HostBuilder

# Projections (KurrentDB subscriptions into RavenDB, MongoDB or PostgreSQL)
dotnet add package SI.Rosetta.Projections.HostBuilder

# Policies (in the domain service: KurrentDB persistent subscriptions, Policy Handlers that send the commands)
dotnet add package SI.Rosetta.Policies.HostBuilder

# BDD Test Kits (in your test projects; the Aggregates and Projections ones bring SI.Rosetta.TestKit.Upcasting for testing upcasters)
dotnet add package SI.Rosetta.Aggregates.TestKit
dotnet add package SI.Rosetta.Policies.TestKit
dotnet add package SI.Rosetta.Projections.TestKit
```

The HostBuilder packages bring in `SI.Rosetta.Aggregates` / `SI.Rosetta.Projections` and every persistence implementation. Your Published Language project (Commands and Events, and their upcasters) only needs `SI.Rosetta.Common`.

### 2. Configure Infrastructure

Whether you're using Aggregates, Projections, or both - the persistence underneath needs to be properly configured. Only the sections for the stores you choose are required.

```json
{
  "RavenDB": {
    "Urls": "your_raven_url;another_raven_url",
    "CertificatePath": "relative/path/to/certificate.pfx",
    "CertificatePassword": "your_password",
    "DatabaseName": "your_db_name"
  },
  "KurrentDB": {
    "ConnectionString": "kurrentdb://localhost:2113?tls=false"
  },
  "MongoDB": {
    "Host": "localhost",
    "Port": "27017",
    "Username": "your_username",
    "Password": "your_password",
    "AuthSource": "your_auth_source",
    "DatabaseName": "your_db_name"
  },
  "PostgreSQL": {
    "ConnectionString": "Host=localhost;Port=5432;Database=your_db_name;Username=your_username;Password=your_password",
    "Schema": "public"
  },
  "Outbox": {
    "CollectionName": "Outbox",
    "EventTTLMinutes": 10080,
    "ExpirationFrequencyMinutes": 2160,
    "PublishBatchSize": 100,
    "PublishPollIntervalMilliseconds": 1000
  }
}
```

`CertificatePath`/`CertificatePassword`, `KurrentDB:CustomProjectionsOwner` (see [Custom Projections](#-example-cross-aggregate-custom-projections)), the MongoDB credentials, `PostgreSQL:Schema` and the whole `Outbox` section (see [Outbox](#-outbox)) are optional.

#### KurrentDB

Rosetta uses `KurrentDB.Client` and is tested against KurrentDB 26.2. A single KurrentDB node is free to run in production from 26.2; clusters need a license.

A service has **one `KurrentDBClient`** (and one `KurrentDBProjectionManagementClient` and `KurrentDBPersistentSubscriptionsClient`), registered as singletons and shared by its Aggregates, Policies and every Projection subscription: a client multiplexes all of them over its gRPC connection. It's created on first use, so registering doesn't connect, and a service starts even while KurrentDB is unreachable: the calls that need it fail until it's back (subscriptions retry, see [Projections at runtime](#projections-at-runtime)). To configure the client yourself, register your own `KurrentDBClient` singleton before calling Rosetta, which keeps it.

#### MongoDB

Rosetta escapes the MongoDB username and password, so they may contain `@`, `:`, `/`, `?`, `#` or `%`. For anything else MongoDB supports (TLS, `mongodb+srv://`, a replica set, several hosts), set the whole connection string instead. It replaces `Host`, `Port`, `Username`, `Password` and `AuthSource`, and when `DatabaseName` isn't set, the database comes from its path:

```json
{
  "MongoDB": {
    "ConnectionString": "mongodb+srv://user:pass@cluster0.example.mongodb.net/your_db_name?retryWrites=true"
  }
}
```

MongoDB Projections need a **replica set**, as each event is committed in a transaction (see [Projections at runtime](#projections-at-runtime)). A single-node replica set is enough: start `mongod --replSet rs0`, run `rs.initiate()` once, and connect with `replicaSet=rs0` (or `directConnection=true`). On a standalone server the Projections don't start, and say so.

Rosetta registers BSON serializers for F# types (`MongoConventions.Register()`, process-wide, so the app's own MongoDB code gets them too): **lists** as arrays, **maps** with string keys as a sub-document and with other keys as an array of `[key, value]` pairs, **unions** as `{ "case": "Crate", "fields": [2, 3] }` (a case without fields has no `fields`), and options as `{ "value": … }` or `null`.

#### PostgreSQL

PostgreSQL stores read models and state-based Aggregates as **rows of your own tables**, which your migrations create, as you create RavenDB's indexes yourself (see [Example: PostgreSQL Projection](#-example-postgresql-projection) and [State-based persistence](#state-based-persistence)), and the [Outbox](#-outbox) in a table of its own.

- `ConnectionString` is required. Rosetta keeps its own connection pool for it, apart from any `NpgsqlDataSource` the app registers, shared by the Aggregates, the Outbox and the Projections of a host.
- `Schema` is optional: the schema of the tables that don't name theirs with `[<Table(…, Schema = …)>]`, `public` unless set. Set it when all your read model (and Aggregate state) tables live in one schema of their own (`read_models`, say). Rosetta qualifies every table with its schema, so the connection string's `Search Path` doesn't change where it writes.
- Rosetta keeps its checkpoints in its own `rosetta.checkpoints` table and the Outbox in `rosetta.outbox` (its publisher's lease in `rosetta.outbox_leases`), which it creates, so the user needs the `CREATE` privilege on the database. A missing database is created when the Projections start or the Outbox first records events, which needs `CREATEDB`; without it, create the database first.

### 3. Register Aggregates & Projections

The first generic argument chooses the Event-Sourced store, the second the store for state-based Aggregates (or Projections).

**F#**

```fsharp
// Aggregates service
open Microsoft.Extensions.Hosting
open SI.Rosetta.Aggregates.HostBuilder

Host.CreateDefaultBuilder(args)
|> fun builder -> UseAggregatesWith<KurrentDB, RavenDB> builder typeof<PersonAggregateHandler>.Assembly
|> fun builder -> UseOutboxWith<RavenDB> builder // the PublishedEvents, recorded in RavenDB (see Outbox)
|> fun builder -> builder.Build().Run()
```

```fsharp
// Projections service
open Microsoft.Extensions.Hosting
open SI.Rosetta.Projections.HostBuilder

Host.CreateDefaultBuilder(args)
|> fun builder -> UseProjectionsWith<KurrentDB, MongoDB> builder typeof<PersonProjection>.Assembly
|> fun builder -> builder.Build().Run()
```

> Each HostBuilder namespace defines its own `KurrentDB`/`RavenDB`/`MongoDB`/`PostgreSQL` marker types (`SI.Rosetta.Policies.HostBuilder` only `KurrentDB`). If one host registers Aggregates with Policies or Projections, qualify them (e.g. `SI.Rosetta.Projections.HostBuilder.RavenDB`, `SI.Rosetta.Policies.HostBuilder.KurrentDB`).

**C#**

```csharp
using Microsoft.Extensions.Hosting;
using SI.Rosetta.Aggregates.HostBuilder;            // extension methods
using Stores = SI.Rosetta.Aggregates.HostBuilder;   // store marker types

Host.CreateDefaultBuilder(args)
    .UseAggregatesWith<Stores.KurrentDB, Stores.MongoDB>(typeof(PersonAggregateHandler).Assembly)
    .UseOutboxWith<Stores.MongoDB>()   // the PublishedEvents, recorded in MongoDB (see Outbox)
    .Build()
    .Run();
```

> In C#, refer to the store marker types through an alias: unqualified `KurrentDB` and `MongoDB` resolve to the `KurrentDB.Client` and `MongoDB.Driver` root namespaces (CS0118).

**`Host.CreateApplicationBuilder` and `WebApplication.CreateBuilder`** (`IHostApplicationBuilder`) have the same `Use…` methods:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.UseAggregatesWith<Stores.KurrentDB, Stores.MongoDB>(typeof(PersonAggregateHandler).Assembly);
builder.Build().Run();
```

```fsharp
let builder = Host.CreateApplicationBuilder(args)
builder.UseProjectionsWith<KurrentDB, MongoDB>(typeof<PersonProjection>.Assembly) |> ignore
builder.Build().Run()
```

And on a plain `IServiceCollection`, the `Add…` methods take the configuration (in F#, also as curried functions: `AddAggregatesWith<…> services configuration assembly`):

```csharp
services.AddProjectionsWith<KurrentDB, RavenDB>(configuration, typeof(PersonProjection).Assembly);
```

| Registration | Use when | Stores |
|---|---|---|
| `UseAggregatesWithEventSourcing<TEventSourced>` | every Aggregate is Event-Sourced | `KurrentDB` |
| `UseAggregatesWithoutEventSourcing<TStateBased>` | every Aggregate persists its state | `RavenDB`, `MongoDB`, `PostgreSQL` |
| `UseAggregatesWith<TEventSourced, TStateBased>` | a mix of both | both of the above |
| `UseOutboxWith<TOutboxStore>` | the Aggregates' PublishedEvents are recorded in an [Outbox](#-outbox) | `RavenDB`, `MongoDB`, `PostgreSQL` |
| `UseOutboxPublisher<TPublisher>` | the Outbox's events are [published](#publishing-the-events) with your `IOutboxPublisher` | the Outbox's |
| `UseProjectionsWith<TEventRepository, TProjectionsStore>` | Projections | `KurrentDB` → `RavenDB`, `MongoDB`, `PostgreSQL` |
| `UseProjectionsWith<TEventRepository, TNoSqlStore, TSqlStore>` | Projections into documents and tables at once | `KurrentDB` → `RavenDB` or `MongoDB`, and `PostgreSQL` |
| `UsePolicies<TEventRepository>` | [Policies](#-policies) and their handlers | `KurrentDB` |

Each `Use…` has an `Add…` counterpart for `IServiceCollection`, and each can be used once per service collection. The stores are a closed set: only Rosetta's own `KurrentDB`, `RavenDB`, `MongoDB` and `PostgreSQL` compile as store arguments (the marker types can't be inherited). Given an assembly, Rosetta finds the Aggregate Handlers, Projections and Projection Handlers in it and registers them.

#### Naming the Handlers and Projections

Instead of the assembly, every `Use…`/`Add…` above (Outbox aside) also takes a function that names what to register, one by one, or the assemblies to find it in, or both:

```fsharp
builder.UseAggregatesWith<KurrentDB, RavenDB>(fun aggregates ->
    aggregates.Handler<PersonAggregateHandler>()                 // under its marker interface, IPersonAggregateHandler
    aggregates.Handler<OrganizationAggregateHandler>()) |> ignore

builder.UseProjectionsWith<KurrentDB, MongoDB>(fun projections ->
    projections.Projection<PersonProjection, PersonEvents>()      // with the Handlers its IAmHandledBy declare
    projections.FromAssemblyOf<OrganizationProjection>()) |> ignore   // and every Projection in that assembly
```

```csharp
builder.UseAggregatesWith<Stores.KurrentDB, Stores.MongoDB>(aggregates =>
    aggregates.Handler<PersonAggregateHandler>());
services.AddProjectionsWith<KurrentDB, RavenDB>(configuration, projections =>
    projections.Projection<PersonProjection, PersonEvents>());
```

| Member | Registers |
|---|---|
| `aggregates.Handler<THandler>()` | the Aggregate Handler, under its marker interface (its first interface that isn't `IAggregateHandler`). One without a marker interface fails when it's registered |
| `projections.Projection<TProjection, TEvents>()` | the Projection, and the Projection Handlers it declares with `IAmHandledBy`. A Projection of another events DU doesn't compile. With `[<DisabledProjection>]` it doesn't run, even when it's named |
| `….FromAssemblyOf<T>()`, `….FromAssembly(assembly)` | everything in the assembly, as when the assembly is passed: every Aggregate Handler, or every active Projection, every Projection Handler and every Custom Projection |

Whatever is both named and found in an assembly is registered once. A named Projection is created without reflection over its events DU. A named Projection of a [Custom Projection](#-example-cross-aggregate-custom-projections) DU also creates its Custom Projection, with the stream constants found in the Projection's assembly. These overloads are methods on `IHostApplicationBuilder`, `IHostBuilder` and `IServiceCollection` (in F# too, with method syntax). Inside the function, `aggregates.HandlerTypes` and `projections.ProjectionTypes`/`HandlerTypes` list what will be registered.

---

## 🧑‍💻 Example: Person Aggregate

### Domain Messages (Published Language)

Every Discriminated Union case wraps exactly **one record**, and record type names must be unique - the record type name (e.g. `PersonRegistered`) is the event type stored in KurrentDB.

```fsharp
open SI.Rosetta.Common

type RegisterPerson = {
    Id: string
    Name: string
}

type ChangePersonName = {
    Id: string
    Name: string
}

type PersonRegistered = {
    Id: string
    Name: string
}

type PersonNameChanged = {
    Id: string
    OldName: string
    NewName: string
}

[<RequireQualifiedAccess>]
type PersonCommands =
    | Register of RegisterPerson
    | ChangeName of ChangePersonName
    interface IAggregateCommands // [REQUIRED]

[<RequireQualifiedAccess>]
type PersonEvents =
    | Registered of PersonRegistered
    | NameChanged of PersonNameChanged
    interface IAggregateEvents // [REQUIRED]
```

### State

```fsharp
type PersonAggregateState() =
    inherit AggregateState<PersonEvents>() // <IAggregateEvents>
    member val Name = "" with get, set

    override this.ApplyEvent(ev) =
        match ev with
        | PersonEvents.Registered ev -> 
            this.Id <- ev.Id
            this.Name <- ev.Name
        | PersonEvents.NameChanged ev -> 
            this.Name <- ev.NewName
```

Each applied event increments `Version`, which is used for optimistic concurrency (every store) and idempotency checks.

### Domain Model

```fsharp
type PersonAggregate() =
    inherit Aggregate<PersonAggregateState, PersonCommands>() // <AggregateState, IAggregateCommands>

    override this.Execute(command: PersonCommands) =
        match command with
        | PersonCommands.Register cmd ->
            if this.State.Version > 0 then
                if this.State.Name <> cmd.Name then
                    raise (DomainException.Named("PersonAlreadyRegistered", "Person already registered"))
            else this.Register cmd
        | PersonCommands.ChangeName cmd ->
            if this.State.Name <> cmd.Name then this.ChangeName cmd

    member private this.Register(cmd: RegisterPerson) =
        let event = PersonEvents.Registered { Id = cmd.Id; Name = cmd.Name }
        this.PublishedEvents.Add event // OPTIONAL: integration events for the outside world (see Outbox)
        this.Apply event

    member private this.ChangeName(cmd: ChangePersonName) =
        let event = PersonEvents.NameChanged { Id = cmd.Id; OldName = this.State.Name; NewName = cmd.Name }
        this.Apply event
```

`this.Apply` only compiles with the events DU of the Aggregate's state: `PersonEvents` here, from `AggregateState<PersonEvents>`.

### Handler

```fsharp
type IPersonAggregateHandler = // [REQUIRED] the Handler is registered in DI under this interface
    inherit IAggregateHandler

// IEventSourcedAggregateRepository - Event Sourcing; IStateBasedAggregateRepository - persist the AggregateState instead
type PersonAggregateHandler(repo: IEventSourcedAggregateRepository) =
    inherit AggregateHandler<PersonAggregate, PersonCommands>() // <Aggregate, IAggregateCommands>
    do base.AggregateRepository <- repo
    interface IPersonAggregateHandler

    override this.ExecuteAsync(command) =
        task {
            match command with
            | PersonCommands.Register cmd -> do! this.IdempotentlyCreateAggregate cmd.Id command
            | PersonCommands.ChangeName cmd -> do! this.IdempotentlyUpdateAggregate cmd.Id command
        }
```

- `IdempotentlyUpdateAggregate` raises `DomainException.Named("PersonDoesNotExist")` when the Aggregate doesn't exist.
- The Aggregate is stored only when its `Version` changed.
- **A conflict is retried at once.** When another command stored the same Aggregate first (`ConcurrencyException`, in any store), the handler loads it again, executes the command and stores it, up to 3 more times, each after a random pause of 1 to 50 ms, so commands that collided don't collide again in step. Only then does the caller see the `ConcurrencyException` (in `SI.Rosetta.Common`). Only the load, `Execute` and store run again, not the rest of `ExecuteAsync`; a create that lost the race runs again on the Aggregate the other command created (its idempotency or `DomainException` applies), and `PublishedEvents` are the last attempt's. Change it per handler, in its constructor: `do base.ConflictRetries <- { Retries = 5; MaxJitter = TimeSpan.FromMilliseconds 100.0 }`, or `ConflictRetries.None`.
- With KurrentDB the stream name is the Aggregate `Id` - use ids like `People-1` so that the `$ce-People` category stream can feed Projections.

### Snapshots

A long-lived event-sourced Aggregate (thousands of events) loads faster from a snapshot. Opt in on its state:

```fsharp
[<Snapshot(100)>]   // every 100 events; [<Snapshot(100, Version = 2)>] ignores the snapshots taken before
type AccountAggregateState() =
    inherit AggregateState<AccountEvents>()
    member val Balance = 0m with get, set
    override this.ApplyEvent(ev) = …
```

- A snapshot is taken after the events are appended, whenever a command takes the `Version` to or past a multiple of `Every`, into the stream `RosettaSnapshots-{Id}` (its own category, so no Projection sees it; only the latest is kept). A failed snapshot write is logged as a Warning, and the command stands.
- Loading reads the latest snapshot, then only the events after it. A snapshot that no longer fits is ignored, and the whole stream read: the state's public settable properties or the attribute's `Version` changed, or the event it ends with isn't in the stream where it was. Raise `Version` when `ApplyEvent` changes what it builds from the same events.
- The state must round-trip as JSON: public properties with public setters (`member val … with get, set`). A `let mutable` field or a private setter fails the first load with an `InvalidOperationException` naming what a snapshot would lose.

### Usage

```fsharp
type PersonConsumer(handler: IPersonAggregateHandler) =
    member this.Consume(cmd: RegisterPerson) =
        task {
            do! handler.ExecuteAsync(PersonCommands.Register cmd)
            let integrationEvents = handler.GetPublishedEvents()
            ()
        }
```

### State-based persistence

| Store | Where the state lives | Where `Version` lives |
|---|---|---|
| RavenDB | the AggregateState document | the document's `@metadata` (`Rosetta-Aggregate-Version`) |
| MongoDB | the AggregateState document, in the pluralized state type name collection | a regular `version` field |
| PostgreSQL | a row of your table, the snake_case plural of the state type name (`PersonAggregateState` → `person_aggregate_states`), a column per property | a regular `version` column |

Every store has optimistic concurrency, as KurrentDB does: a write never overwrites another command's. A new Aggregate is stored only while its `Id` doesn't exist (RavenDB: an empty change vector; MongoDB: `InsertOne`; PostgreSQL: `insert … on conflict (id) do nothing`), a loaded one only while the stored state is still at the version it was loaded at (RavenDB: the `@metadata` version checked, then saved over that document's change vector; MongoDB: `ReplaceOne` filtered on `_id` and `version`; PostgreSQL: `update … where id = … and version = …`); otherwise `ConcurrencyException`, and nothing is written, its Outbox events included, and the handler runs the command again at once (see [Handler](#handler)).

The PostgreSQL tables are yours, mapped [as read models are](#how-the-rows-are-mapped) (`[<Table>]`, `[<Column>]`, the same column types; `Id` the key, `Version` a `bigint`), and the app can query them with SQL. Rosetta never creates or changes them: the first time a state type is used, its table is checked (it exists, has a column per property, and a primary key or unique index on `id`), and until it matches, every command on that type fails with an `InvalidOperationException` saying what's missing.

```sql
create table person_aggregate_states (
    id text primary key,
    version bigint not null,
    name text not null);
```

```fsharp
builder.UseAggregatesWith<KurrentDB, PostgreSQL>(typeof<PersonAggregateHandler>.Assembly) |> ignore
builder.UseOutboxWith<PostgreSQL>() |> ignore
```

---

## 📤 Outbox

The Outbox records the **PublishedEvents** of every Aggregate that's stored, and its publisher sends them to the outside world (a message broker, other services) without losing any. Register it next to the Aggregates, before or after them:

```fsharp
Host.CreateDefaultBuilder(args)
|> fun builder -> UseAggregatesWith<KurrentDB, RavenDB> builder typeof<PersonAggregateHandler>.Assembly
|> fun builder -> UseOutboxWith<RavenDB> builder
|> fun builder -> UseOutboxPublisher<YourEventPublisher> builder   // optional, your own IOutboxPublisher: see Publishing the events
|> fun builder -> builder.Build().Run()
```

```csharp
builder.UseAggregatesWith<Stores.KurrentDB, Stores.RavenDB>(typeof(PersonAggregateHandler).Assembly);
builder.UseOutboxWith<Stores.RavenDB>();
builder.UseOutboxPublisher<YourEventPublisher>();   // optional, your own IOutboxPublisher: see Publishing the events
```

The Outbox store is `RavenDB`, `MongoDB` or `PostgreSQL`, configured by its section as in [Configure Infrastructure](#2-configure-infrastructure). The Outbox's own settings come from the optional `Outbox` section:

```json
{
  "Outbox": {
    "CollectionName": "Outbox",
    "EventTTLMinutes": 10080,
    "ExpirationFrequencyMinutes": 2160
  }
}
```

| Setting | Unless set | |
|---|---|---|
| `CollectionName` | `Outbox` | the collection the events are recorded in; in PostgreSQL, the table `rosetta.{snake_case}` (`rosetta.outbox`) |
| `EventTTLMinutes` | events are kept until deleted | how long an event is kept, in minutes: from its recording, or with a publisher from its publication |
| `ExpirationFrequencyMinutes` | `2160` (36 hours) | **RavenDB and PostgreSQL**: how often RavenDB deletes the expired events, in minutes, when the Outbox turns Document Expiration on, or how often, at most, the PostgreSQL Outbox deletes them itself (see [Expiry](#expiry)). MongoDB's TTL monitor runs every 60 seconds by itself |
| `PublishBatchSize` | `100` | with a publisher: how many events it reads at a time |
| `PublishPollIntervalMilliseconds` | `1000` | with a publisher: how long it waits before looking again, when it found less than a full batch |

`configure` changes them in code, after the configuration is read (and `PublishLeaseDuration`, 30 seconds, see [Publishing the events](#publishing-the-events)):

```fsharp
builder.UseOutboxWith<RavenDB>(fun outbox ->
    outbox.EventTTL <- Nullable(TimeSpan.FromDays 7.0)
    outbox.ExpirationFrequency <- TimeSpan.FromHours 1.0) |> ignore
```

```csharp
builder.UseOutboxWith<Stores.RavenDB>(outbox =>
{
    outbox.EventTTL = TimeSpan.FromDays(7);
    outbox.ExpirationFrequency = TimeSpan.FromHours(1);
});
```

### When the events are recorded

Every command that completes records the PublishedEvents of its Aggregate. When the command changed the Aggregate's `Version`, they're recorded as the Aggregate is stored, and whether the two writes are one transaction depends on where the Aggregate lives:

| Aggregate | Outbox | The events are recorded |
|---|---|---|
| state-based, in RavenDB | `RavenDB` | with the state, in one `SaveChanges`: both are saved, or neither |
| state-based, in MongoDB | `MongoDB` | with the state, in one transaction: both are saved, or neither. MongoDB transactions need a replica set (a single node is enough) |
| state-based, in PostgreSQL | `PostgreSQL` | with the state, in one transaction: both are saved, or neither |
| event-sourced, in KurrentDB, or state-based in another store | `RavenDB`, `MongoDB` or `PostgreSQL` | right after the Aggregate is stored. The two stores can't share a transaction, so a crash in between leaves the Aggregate stored without its events in the Outbox, until the command is repeated |

A command that changed nothing, e.g. an idempotent repeat, stores nothing, but the events it published are recorded on their own. So **publish the events in the idempotent branch too**: when a crash stored an Aggregate without recording its events, the redelivered command (from a RabbitMQ queue, say) is idempotent, and records them this time.

```fsharp
| PersonCommands.Register cmd ->
    if this.State.Version > 0 then
        if this.State.Name <> cmd.Name then
            raise (DomainException.Named("PersonAlreadyRegistered", "Person already registered"))
        // Idempotent: nothing changes, but the event is published again
        this.PublishedEvents.Add(PersonEvents.Registered { Id = cmd.Id; Name = cmd.Name })
    else this.Register cmd
```

The Outbox keeps **one record per event**. An event's `Id` comes from what makes it that event: the Aggregate, its `Version`, the event's position among the command's PublishedEvents, its type and its data. A repeat publishes the same events at the same `Version`, so they get the same `Id`s, and the Outbox only adds the ones it doesn't hold: the record that's there stays exactly as it was, published or not, so it isn't published again. RavenDB checks which events it holds, and saves the others on condition they're still new: if a concurrent repeat recorded one meanwhile, the save fails with `ConcurrencyException` (Rosetta's, wrapping RavenDB's; the handler runs the command again at once) instead of overwriting it. MongoDB upserts with `$setOnInsert`, PostgreSQL inserts with `on conflict (id) do nothing`.

An event published again after the Aggregate changed further has a later `Version`, so it's recorded again. Whatever consumes the events must still handle duplicates (as with any broker's redeliveries), and the `Id` serves as their message id.

A rejected command (`DomainException`) or a failed store (`ConcurrencyException`) records nothing.

### The recorded events

Each PublishedEvent is one document (`RavenDBOutboxEvent`, `MongoDBOutboxEvent`), or one row of the PostgreSQL table, with the same fields as snake_case columns (`data` is `json`, not `jsonb`, so the text is kept as it is, and `expires_at` holds the expiry):

| Field | |
|---|---|
| `Id` | a UUID v8 from the SHA-256 of the Aggregate, its `Version`, the event's `Position`, `EventType` and `Data`: the same event published again has the same `Id`. In RavenDB, the document id is `{CollectionName}/{Id}` |
| `Aggregate`, `AggregateId` | the Aggregate that published it, e.g. `Person` and `People-1` |
| `Version` | the Aggregate's `Version` after the command |
| `Position` | the event's place among the PublishedEvents of its command, from 0 |
| `EventsUnionClrType` | the events union it's a case of, as `Namespace.Type, Assembly` (no version), e.g. `MyApp.PL.PersonEvents, MyApp.PL`: what the publisher decodes it as. `null` in records from before 1.38 |
| `EventClrType` | the case's record type as it was when recorded, e.g. `MyApp.PL.PersonRegistered, MyApp.PL`, for tools. `null` in records from before 1.38 |
| `EventType`, `Data` | the event as KurrentDB stores it: the name its record is stored under, and the record as JSON, exactly as written |
| `RecordedAt` | when it was first recorded, in UTC. In `RecordedAt` and `Position` order, the events read back in the order they were recorded |
| `TraceParent`, `TraceState` | the command's W3C trace context, so publishing the event can continue the command's trace |
| `PublishedAt` | when the publisher published it, in UTC; `null` until then |

### Publishing the events

Implement `IOutboxPublisher` (one event to your broker: `PublishAsync(publication: OutboxPublication, cancellationToken)`), and register it with `UseOutboxPublisher<T>()` on `IHostApplicationBuilder`/`IHostBuilder`, or `AddOutboxPublisher<T>()` on `IServiceCollection`. It's a singleton made by DI, so it can take services; it needs `UseOutboxWith`, before or after it, and runs in any process that can load the events' assembly.

Rosetta decodes each event through the registered upcasters, so your app keeps no mapping from Aggregates to events unions. The `OutboxPublication` (built per call, never stored) holds:

- the event: `Event` (the union case, as the Aggregate published it), `EventRecord` and `EventRecordType` (the case's record), `EventsUnionType`, `EventTypeName` and `EventJson` (as stored);
- its identity: `EventId`, the same for every repeat (the message id);
- its origin: `AggregateName`, `AggregateId`, `AggregateVersion`, `PositionInCommand`, `RecordedAt`, `CommandTrace` (while `PublishAsync` runs, `Activity.Current` is Rosetta's publish span, a child of it: propagate that);
- `Attempt`: 1, more when earlier attempts threw.

A typed bus routing per union (Rebus, MassTransit) sends `Event`; routing per event or mapping to a contract, `EventRecord`; forwarding bytes (raw RabbitMQ, Kafka), `EventJson` typed by `EventTypeName`:

```fsharp
type YourEventPublisher(channel: IChannel) =
    interface IOutboxPublisher with
        member this.PublishAsync(publication, cancellationToken) =
            // send publication.EventJson as publication.EventTypeName, with publication.EventId as the message id,
            // and return once the broker confirms it
            …

type RebusOutboxPublisher(bus: IBus) =
    interface IOutboxPublisher with
        member _.PublishAsync(publication, _) =
            let headers = Dictionary<string, string>()
            headers.[Headers.MessageId] <- string publication.EventId
            match Activity.Current with
            | null -> ()
            | activity -> headers.["traceparent"] <- activity.Id
            bus.Publish(publication.Event, headers)
```

A hosted service then loops: it takes or renews the Outbox's **lease** (one instance of the app publishes at a time, renewing it during a long batch; the others check every half lease and take over when it's handed over, as a stopping instance does, or has expired, 30 s by default), reads up to `PublishBatchSize` unpublished events, publishes them **one at a time, in order** (as recorded, and each Aggregate's in `Version` order even if the instances' clocks disagree), and marks the published ones (`PublishedAt`). A full batch is followed by the next at once; otherwise it waits `PublishPollIntervalMilliseconds`.

- **Failures**: when `PublishAsync` throws, the events before it are marked, and publishing restarts from the failed one after 1, 2, 4, 8, 16, then every 30 s, logged as an Error, as Critical at the 5th failure in a row, and "RECOVERED" once it publishes again. The later events wait: the order holds.
- **An event that can't be decoded** (a record from before 1.38, a union whose assembly isn't loaded or was renamed, a case the union lacks after the upcasters) is held the same way: "The outbox {Collection} cannot decode {EventType} as {EventsUnionClrType}: {Reason}", Critical at the 5th. Fix or delete the record and publishing goes on, in order; nothing is skipped.
- **At least once**: a crash between publishing and marking publishes the event again, with the same `Id`. Use it as the message id, and dedupe on it in consumers.
- **Marked, not deleted**: the Outbox records an event once because it still holds it, so a repeat of the command doesn't record, and publish, it again. With `EventTTLMinutes`, an event expires that long after its publication; an unpublished one never expires.
- **What's unpublished**: `PublishedAt` explicitly `null`. In RavenDB and MongoDB a record without the field (recorded before the publisher was registered) is taken to be your own former publisher's, and isn't published. PostgreSQL adds a `published_at` column to an existing table, so the rows already there **are** published: delete the ones already sent first.
- **The lease** is the document `OutboxLeases/{CollectionName}` in RavenDB, a document of the `OutboxLeases` collection (`_id` = `CollectionName`) in MongoDB, a row of `rosetta.outbox_leases` (by the database's clock) in PostgreSQL.
- Each publication is a Producer span `{Aggregate} {EventType} publish` continuing the command's trace (tagged `rosetta.event.case`), counted in `rosetta.outbox.published` by `rosetta.outcome` (`published`, `failed`, `undecodable`).
- **Upgrading from 1.37**: `PublishAsync` takes an `OutboxPublication` instead of the `OutboxEvent` (`EventJson`, `EventTypeName`, `EventId`, `CommandTrace` for `Data`, `EventType`, `Id`, `TraceParent`). Records written by 1.37 have no `EventsUnionClrType`: let 1.37's publisher drain the Outbox before deploying 1.38; a record still left holds the publisher until you publish or delete it.

Without `UseOutboxPublisher`, publishing is up to you (a RavenDB data subscription, a MongoDB change stream, a connector of your broker). `OutboxEvents.Decode` reads a recorded event back into its events union, through the upcasters, as the built-in publisher does:

```fsharp
match OutboxEvents.Decode upcasters recorded with
| Ok event -> ()     // publish it: a PersonEvents case, say
| Error error -> ()  // OutboxDecodeError.NoEventsUnion, UnknownEventsUnion or UnknownEventType; error.Reason says why
```

### Expiry

With `EventTTLMinutes`, each event expires that long after it was recorded, or, with a publisher, that long after it was published (an event waiting to be published never expires). The expiry is stored in each event, so a changed TTL applies to the events recorded (or published) from then on.

- **RavenDB** keeps it in the document's `@expires` metadata, which only Document Expiration acts on. The Outbox turns Document Expiration on for the database (once, on first use) when it's off, deleting the expired documents every `ExpirationFrequencyMinutes`: 36 hours unless set, the shortest frequency a RavenDB Community licence allows, so it works with every licence. An expired event can therefore stay up to that long after its TTL; with a licence that allows it, set a shorter frequency. The Outbox leaves an existing Document Expiration configuration alone, frequency included. In two cases it can't turn Document Expiration on, so turn it on yourself (Studio: Settings → Document Expiration):
  - a certificate that can't read the database record can't check it;
  - a licence that doesn't allow the frequency refuses it (`LicenseLimitException`). The Outbox logs a Warning once, and the commands go on: the events are recorded, they just aren't deleted until Document Expiration is on, with a frequency the licence allows.
- **MongoDB** keeps it in an `expiresAt` field, which a TTL index the Outbox creates on first use acts on. MongoDB deletes expired documents every 60 seconds.
- **PostgreSQL** has no TTL: it keeps the expiry in an `expires_at` column (indexed), and the Outbox deletes the expired rows itself (`delete … where expires_at < now()`) after recording or publishing events, at most every `ExpirationFrequencyMinutes` (and the first time after the process starts). A failed deletion is logged as a Warning and doesn't fail the command.

---

## 🔔 Policies

A **Policy** reacts to the events of a stream: when a group's reservation is made, issue a voucher. It's declared like a Projection, with **Policy Handlers** that do the reacting, but it has no read model and no store of its own, so it lives in the domain service, next to the Aggregates.

```fsharp
[<ReactsTo("$ce-Reservations")>]
type VoucherPolicy() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>

and VoucherPolicyHandler(bus: IBus, settings: VoucherSettings) =
    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(event, origin) =
            task {
                match event with
                | ReservationEvents.Made made when made.Guests >= settings.MinimumGuests ->
                    let headers = Dictionary<string, string>()
                    let voucherId = made.Id.Replace("Reservations-", "Vouchers-")
                    headers.[Headers.MessageId] <- string (origin.CommandId voucherId)   // the same every time the event is handled again
                    do! bus.SendLocal(VoucherCommands.Issue { Id = voucherId; Reservation = made.Id; Email = made.Email }, headers)
                | _ -> ()
            }

builder.UsePolicies<SI.Rosetta.Policies.HostBuilder.KurrentDB>(typeof<VoucherPolicy>.Assembly) |> ignore
builder.Services.AddHealthChecks().AddRosettaPolicies() |> ignore
```

- A handler does the whole reaction: sends a command to a bus, runs it on an Aggregate Handler (take `IVoucherAggregateHandler` instead of the bus), calls a service. Handlers are resolved from DI for each event, as transients, so each takes what it needs; several run in the order the Policy declares them.
- Each Policy reads its stream through a **KurrentDB persistent subscription group**, named after it (`Voucher`), which Rosetta creates the first time, **from the stream's end**: a Policy reacts to the events stored from then on, not to the history before it. KurrentDB keeps its position, so an event that isn't acknowledged (the application stopped or crashed on it) is delivered again.
- The event is acknowledged once all its handlers have returned. When one throws, the event is handled again by every handler, from the first, after 1, 2 and 4 s (`PolicyRetries`), then **parked**: logged as an Error, counted in `rosetta.policy.parked`, and kept by KurrentDB until it's replayed (*Replay Parked Messages* on the group, or `ReplayParkedMessagesToStreamAsync`). The Policy goes on with the next event, so a parked event is passed by the ones after it.
- `[<ReactsTo("…", ReplayParkedOnStart = true)>]` replays the group's parked events once each time the application starts, before the Policy subscribes: deploying a fix restarts the application, so the events the bug parked are handled by the fixed handlers. Rosetta reads the parked stream itself and takes each event out only once it's handled, or parked anew, so a crash or a KurrentDB restart during the replay loses none. Not KurrentDB's *Replay Parked Messages*: it empties the parked stream before the events are handled.
- An event the Policy's DU has no case for is skipped. Delivery is at least once and the order isn't strict, so handlers and their commands are idempotent, with ids from the event.
- A dropped subscription subscribes again, waiting longer each time; the `rosetta-policies` health check reports each Policy Running, Retrying or Faulted.
- Test them with the **Policies Test Kit**: `do! this.Given(event)`, then assert on the fakes the handler was given (a fake bus).

See [Policies](https://si-informational-systems.github.io/Rosetta/concepts/policies/) for the whole story: why not a Projection, the group's settings, retries, parking and replays, ordering.

---

## 📊 Example: Person Projection

```fsharp
[<AutoOpen>]
module ProjectionStreamNames =
    [<Literal>]
    let PersonStream = "$ce-People"

[<CLIMutable>]
type Person = {
    Id: string
    Name: string
}

[<HandlesStream(ProjectionStreamNames.PersonStream)>]
type PersonProjection() =
    inherit Projection<PersonEvents>() // <IAggregateEvents>
    interface IAmHandledBy<PersonProjectionHandler, PersonEvents> // <IProjectionHandler, IAggregateEvents>

and PersonProjectionHandler(store: INoSqlStore) =
    interface IProjectionHandler<PersonEvents> with
        member this.Handle(event, checkpoint) =
            task {
                match event with
                | PersonEvents.Registered e ->
                    do! store.StoreAsync({ Id = e.Id; Name = e.Name } : Person)
                | PersonEvents.NameChanged e ->
                    do! this.Project(e.Id, fun person -> { person with Name = e.NewName })
            }

    member private this.Project(id: string, update: Person -> Person) =
        task {
            let! person = store.LoadAsync<Person>(id)
            do! store.StoreAsync(update person)
        }
```

- A Projection can be handled by several Handlers - add one `IAmHandledBy<…>` per Handler. They run in the order the Projection declares them.
- **Upgrading from 1.41**: a Policy's `ReplayParkedOnStart` no longer asks KurrentDB to replay (which empties the parked stream before the events are handled, so a KurrentDB restart lost them): Rosetta replays them itself, taking each out of the parked stream once handled or parked anew. KurrentDB's own parked count doesn't see that, so alert on the new gauge `rosetta.policy.parked_events` instead. `PolicyRetries` has a new field, `ParkedCountInterval` (15 s by default): a `PolicyRetries` built without `with` needs it. `IPolicySubscription.ReplayParkedAsync` takes the handling (`handle`) and answers a `ParkedReplay`, and `ParkedCountAsync` is new: only another event store's implementation is concerned. `PolicyOrigin.CommandId(key)` is new: use it rather than `CommandId(index)` when the commands come from a query.
- **Upgrading from 1.40**: an F# Projection with several Handlers ran them last declared first before 1.41 (the order .NET lists the interfaces the F# compiler emitted), not in declaration order as documented. They now run in declaration order: if a Handler relied on reading what one declared after it wrote in the same event, swap their declarations to keep the old order. Single-Handler and C# Projections run as before.
- The Projection type is only a declaration: Rosetta reads its attributes and `IAmHandledBy<…>`, and never creates it. Its dependencies go in its Handlers, which are resolved from DI as transient services and can take any registered service. An effect after projecting (a message) is a Handler too; a command in reaction to an event is a [Policy](#-policies).
- `IAmHandledBy<Handler, Events>` must name the Projection's own events DU: a Handler of another DU doesn't compile (FS0366 "No implementation was given for 'abstract IProjectionOf.EventsType…'" on that line).
- Checkpoints are stored per Projection (`Checkpoints-{ProjectionName}`), so a restarted service continues where it stopped.
- Add `[<DisabledProjection>]` to switch a Projection off.

### Projections at runtime

- Projections run in a `BackgroundService`. The application finishes starting right away, and stopping it (Ctrl+C) cancels every subscription immediately.
- **Each event is one transaction.** The Projection's Handlers run inside it **one at a time, in the order the Projection declares them** (`IAmHandledBy`), so a Handler sees what the ones before it wrote. Then the event's checkpoint is written in the same transaction, and it's committed: one session's `SaveChanges` in RavenDB, a transaction in MongoDB or PostgreSQL.
- When a Handler fails, the event stops there: the `ProjectionException` holds that failure, and **nothing is written**, neither the earlier Handlers' writes nor the checkpoint. The event is handled again, by every Handler, from the read models as they were. So a read model that adds one for each event (analytics, totals) counts each event once, however often it's retried. A commit that failed may still have been written (its reply lost): before the event is handled again, the stored checkpoint is read, and an event it already includes isn't handled twice.
- **A conflict is retried at once.** When the event's transaction fails on Rosetta's `ConcurrencyException` (a Handler that runs a command lost to another) or on a conflict of the store itself (MongoDB a write conflict, labelled `TransientTransactionError`; PostgreSQL a deadlock `40P01` or a serialization failure `40001`; RavenDB its `ConcurrencyException`), the event is handled again in a new transaction, up to 3 more times, each after a random pause of 1 to 50 ms. Only then does the failure reach the subscription, which backs off as below; a conflict that resolves isn't logged and doesn't resubscribe. To change it for every Projection, register a `ConflictRetries` (`SI.Rosetta.Common`): `services.AddSingleton<ConflictRetries>({ Retries = 5; MaxJitter = TimeSpan.FromMilliseconds 100.0 })`, or `ConflictRetries.None`.
- The transaction stays open while the Handlers run. Effects outside the read models (a command to an Aggregate, a message, an HTTP call) aren't in it: they run before the commit, and again when the event is retried, so they must be idempotent, and quick.
- In RavenDB, a document loaded in the event and changed in place is saved with it too, as in any session. Storing a new object under a loaded document's Id (an F# record copied with `with`) replaces it. A Projection marked `[<ClusterWideTransaction>]` (RavenDB only; MongoDB and PostgreSQL refuse it at startup) handles each event in a cluster-wide session (or only the events whose record types it names, `[<ClusterWideTransaction(typeof<ReservationMade>)>]`; the others in a normal session), so its Handlers can change compare-exchange values in it (`RavenDbProjectionTransaction.Current`, the event's session) together with its documents and checkpoint; a value changed in between is a conflict, retried at once. The store loads each document before writing it and writes a new object's values onto the loaded one, as the documents' atomic guards require.
- Every store call joins the event's transaction, so a Handler just calls `StoreAsync`, `StoreManyAsync`, `DeleteAsync` or `DeleteManyAsync`. Outside a Projection's Handlers (in an API, say), the stores write straight away: each `StoreAsync` on its own, and each `StoreManyAsync`/`DeleteManyAsync` all or nothing.
- **MongoDB needs a replica set** for the transactions (a single node is enough). On a standalone server the Projections don't start, with an error that says how to set one up.
- **A Projection never stops the application.** When it fails (KurrentDB or the read store unavailable, a Handler that throws, a conflict that outlasted its immediate retries), it resubscribes from its last checkpoint, waiting **1, 2, 4, 8, 16 s, then 30 s** between attempts, for as long as it takes; the other Projections keep running. Only progress resets the count: a handled event, or catching up with the stream (not the subscription's confirmation).
- After **5 failures in a row** without progress (usually the same event failing: a bug), it's **Faulted**: logged as Critical once and reported Unhealthy, and it keeps retrying every 30 s, so a fixed version picks it up. When it handles events again, it logs that it recovered.
- An event the Projection's events DU has no case for **stops** that Projection at once, since retrying can't help (see [Evolving events](#-evolving-events-upcasting-and-unknown-events)). So does a startup error that's the same on every attempt: a configuration mistake, MongoDB without a replica set, or a [ProjectionVersion](#rebuilding-a-projection) older than its read models. A startup error that can heal (a database still booting) is retried like a failure.
- The **health check** reports every Projection: `builder.Services.AddHealthChecks().AddRosettaProjections()` adds `rosetta-projections`, **Healthy** when they all run, **Degraded** while one starts or retries, **Unhealthy** when one is Faulted or stopped. Its data has each Projection's state, stream, checkpoint, failures in a row, last error and since when. For metrics-based alerting, the gauge `rosetta.projections.unhealthy` reports 1 for each Projection that is Faulted or stopped and 0 for the others, tagged `rosetta.projection` and `rosetta.state`: alert when its sum is above 0. The counter `rosetta.projection.faults` counts the faults and stops as they happen.
- To stop the application instead, for a process that only runs Projections under an orchestrator that restarts it, add `projections.StopApplicationOnFailure()` to the registration: a Projection that faults, stops or can't start then stops the application, logged as Critical, with `Environment.ExitCode` 1.
- With `StopApplicationOnFailure`, a C# `void Main` exits with `Environment.ExitCode` on its own. An F# `main` returns its exit code explicitly, so return `Environment.ExitCode`, or the process exits with 0 and restart policies won't notice the failure:

```fsharp
host.Run()
Environment.ExitCode
```

### Rebuilding a projection

A Projection declares the read models it writes, one `IProjectInto<…>` each. When its Handlers change what they write, bump its version: on the next start, Rosetta empties those read models' tables (PostgreSQL) or collections (RavenDB, MongoDB), resets its checkpoint, and the Projection projects its stream again from the start.

```fsharp
[<HandlesStream("$ce-People"); ProjectionVersion(2)>]
type PersonProjection() =
    inherit Projection<PersonEvents>()
    interface IAmHandledBy<PersonProjectionHandler, PersonEvents>
    interface IProjectInto<Person>
```

- Without the attribute the version is 0, so the first `ProjectionVersion(1)` rebuilds too. The version is kept with the checkpoint.
- A read model belongs to one Projection: two that declare the same one fail at registration, so rebuilding one never empties the other's.
- A Projection that can be rebuilt (a `ProjectionVersion` above 0, or a `cp-` stream) must declare its read models with `IProjectInto`, or registering it fails: replaying its stream over read models nothing emptied would apply every event twice. `[<RebuildWithoutClearing>]` allows it when every Handler only overwrites whole documents or rows.
- Until it has caught up, a rebuilt Projection's read models are partial.
- A Projection whose version is lower than its read models' (an older deployment still running) doesn't start.

---

## 🐘 Example: PostgreSQL Projection

With PostgreSQL, a read model is a row of your table, and the Handlers store, load and delete it by key exactly as with documents: they take `ISqlStore` instead of `INoSqlStore`, and nothing else changes. So the [Test Kit](#projections) runs them in memory too. The tables are yours: your migrations create them, with their indexes, views and anything else, and the query side reads them with whatever SQL it likes. Rosetta only writes the rows.

### The read models

```fsharp
open System
open System.ComponentModel.DataAnnotations          // [<Key>]
open System.ComponentModel.DataAnnotations.Schema   // [<Table>], [<Column>]

[<CLIMutable>]
type Reservation = {                   // reservations
    Id: string                         // id: the key, by convention
    HubId: string                      // hub_id
    SessionDate: DateOnly              // date
    StartsAt: DateTime                 // timestamptz, written as UTC
    Total: decimal                     // numeric
    PromoCode: string option           // a nullable column
    GamesPlayed: string list           // text[]
    Channel: Channel                   // an enum or a union without fields: its name, as text
    Pricing: Pricing }                 // anything else (a record, a union with fields): jsonb

[<CLIMutable; Table("area_hours")>]     // the name, when the convention doesn't fit
type AreaHour = {
    [<Key>] AreaId: string             // a composite key: [<Key>] on each part, in order
    [<Key>] HourStart: DateTime
    ReservationId: string
    Guests: int }
```

### The tables, in your migrations

```sql
create table reservations (
    id text primary key,
    hub_id text not null,
    session_date date not null,
    starts_at timestamptz not null,
    total numeric(12, 2) not null,
    promo_code text,
    games_played text[] not null,
    channel text not null,
    pricing jsonb not null);

create table area_hours (
    area_id text not null,
    hour_start timestamptz not null,
    reservation_id text not null,
    guests int not null,
    primary key (area_id, hour_start));
```

### The Projection

```fsharp
[<HandlesStream("$ce-Reservations")>]
type ReservationAnalyticsProjection() =
    inherit Projection<ReservationEvents>()
    interface IAmHandledBy<ReservationAnalyticsHandler, ReservationEvents>
    interface IProjectInto<Reservation>       // the tables it writes: checked at startup, emptied on a rebuild
    interface IProjectInto<AreaHour>

and ReservationAnalyticsHandler(store: ISqlStore) =
    interface IProjectionHandler<ReservationEvents> with
        member this.Handle(event, checkpoint) =
            task {
                match event with
                | ReservationEvents.Made e ->
                    do! store.StoreAsync(
                            { Id = e.Id; HubId = e.HubId; SessionDate = e.SessionDate; StartsAt = e.StartsAt; Total = e.Total
                              PromoCode = e.PromoCode; GamesPlayed = e.Games; Channel = e.Channel; Pricing = e.Pricing })
                    do! store.StoreManyAsync(
                            [| for hour in e.Hours -> { AreaId = e.AreaId; HourStart = hour; ReservationId = e.Id; Guests = e.Guests } |])
                | ReservationEvents.Repriced e ->
                    let! reservation = store.LoadAsync<Reservation>(e.Id)
                    if not (isNull (box reservation)) then
                        do! store.StoreAsync({ reservation with Total = e.Total })
                | ReservationEvents.Cancelled e ->
                    do! store.DeleteAsync<Reservation>(e.Id)
                    do! store.DeleteManyAsync<AreaHour>(
                            [| for hour in e.Hours -> box (e.AreaId, hour) |])   // a composite key, as a tuple
            }
```

Register it with `PostgreSQL` as the store, or next to a document store:

```fsharp
open SI.Rosetta.Projections.HostBuilder

builder.UseProjectionsWith<KurrentDB, PostgreSQL>(typeof<ReservationAnalyticsProjection>.Assembly) |> ignore
// or documents and tables in one app: RavenDB or MongoDB first, then PostgreSQL
builder.UseProjectionsWith<KurrentDB, RavenDB, PostgreSQL>(typeof<ReservationAnalyticsProjection>.Assembly) |> ignore
```

```csharp
using Stores = SI.Rosetta.Projections.HostBuilder;

builder.UseProjectionsWith<Stores.KurrentDB, Stores.RavenDB, Stores.PostgreSQL>(typeof(ReservationAnalyticsProjection).Assembly);
```

### How the rows are mapped

| Field type | Column | |
|---|---|---|
| `string`, `int16`, `int`, `int64`, `single`, `double`, `decimal`, `bool`, `Guid`, `byte[]` | `text`, `smallint`, `int`, `bigint`, `real`, `double precision`, `numeric`, `boolean`, `uuid`, `bytea` | as Npgsql maps them |
| `DateTime`, `DateTimeOffset` | `timestamptz` | written as UTC (a `DateTime` of unspecified kind is taken as UTC) |
| `DateOnly`, `TimeOnly`, `TimeSpan` | `date`, `time`, `interval` | |
| an enum, a union whose cases have no fields | `text` | the name of the value or case |
| an array or F# list of the plain types in the first three rows | an array (`text[]`, `int[]`…) | arrays of enums or unions go to `jsonb` |
| `'T option` | the column of `'T`, nullable | `None` is `NULL` |
| anything else: records, unions with fields, maps | `jsonb` | as Rosetta writes events (System.Text.Json) |

- **Names:** a table is the snake_case plural of the type (`Reservation` → `reservations`, `AreaHour` → `area_hours`), a column the snake_case of the field (`SessionDate` → `session_date`), in the configured `Schema`. `[<Table("…", Schema = "…")>]` and `[<Column("…")>]` name them otherwise.
- **Keys:** `Id`, or `[<Key>]` on each part of a composite key. `LoadAsync`, `LoadManyAsync`, `DeleteAsync` and `DeleteManyAsync` take a composite key as a tuple of its parts, in order.
- **Read models** are F# records, or classes with a parameterless constructor and settable properties.
- **Writes:** `StoreAsync` upserts the whole row on its key (`insert … on conflict (key) do update`). An update is load, change, store; `LoadAsync` returns `null` for a missing row, so check it. Within an event, the writes go to PostgreSQL as one batch, sent before the next load and with the checkpoint, so a Handler reads back what it wrote.
- **Checked at startup:** each `IProjectInto` table must exist, have a column for every field, and have a primary key or unique index on exactly the key columns. When it doesn't, the Projection retries (your migrations may still be running) and reports what's missing, until it does. Column types aren't checked: a mismatch fails on the first write or read.
- **One store per Projection.** With both stores registered, a Projection whose Handlers take `INoSqlStore` writes to RavenDB or MongoDB, one whose Handlers take `ISqlStore` to PostgreSQL, each in its own store's transactions and with its checkpoint there. One whose Handlers take both fails at startup: a transaction can't span two databases, so split it in two.
- **Rebuilds** [truncate](#rebuilding-a-projection) every `IProjectInto` table of the Projection, in one statement.

### Guidelines for PostgreSQL read models

- **Documents or tables?** Documents for views read whole, the way a screen shows them; tables for facts you'll aggregate, filter and join with SQL, in queries nobody has written yet (analytics, reports, exports).
- **The migrations own the schema.** Create and change the tables in the app's migrations, deployed before the Projections that need them. When a read model gains a field, add its column in a migration, and bump the Projection's [`ProjectionVersion`](#rebuilding-a-projection) when the existing rows need the new value.
- **Match the table to the record.** Make a column `not null` unless its field is an `option`; use `timestamptz` for `DateTime` and `DateTimeOffset`, `numeric` for `decimal`, `jsonb` for nested records. A column the record doesn't have is never written, so give it a default or let it be null.
- **Key on what the events carry.** A Handler finds a row again by its key, so the key must come from the events: the Aggregate's `Id`, or a composite key (`area_id`, `hour_start`) for one row per thing per period.
- **Only the Projection writes its tables.** Read them from anywhere (views, reports, the API), but don't write them elsewhere, and don't let other tables reference them with foreign keys: a rebuild truncates them. Foreign keys between the tables of one Projection are fine, as they're truncated together.
- **Index for your queries.** Rosetta only needs the key; add the indexes your queries need in the same migrations.
- **Counters count once.** An analytics row that adds one per event (load, add one, store) is safe: the event's writes and its checkpoint commit together, and a retried event starts from the rows as they were.
- **Size Rosetta's pool.** Each event holds a connection from Rosetta's own pool while its Handlers run, so `Maximum Pool Size` in the connection string (100 by default) must cover the Projections running at once, besides the app's own pool.
- **Test the Handlers in memory, the mapping once.** The [Projections Test Kit](#projections) runs `ISqlStore` Handlers without a database. Add one integration test that applies your migrations to a real PostgreSQL and starts the Projections, so the startup check validates every table.

---

## 📊 Example: Cross-Aggregate Custom Projections

Custom Projections combine events from several Aggregates into one stream. Rosetta generates and deploys the KurrentDB JavaScript projection for you on startup.

```fsharp
[<AutoOpen>]
module ProjectionStreamNames =
    [<Literal>]
    let PersonStream = "$ce-People"
    [<Literal>]
    let OrganizationStream = "$ce-Organizations"
    [<Literal>]
    let TotalPeopleAndOrganizationsStream = "cp-TotalPeopleAndOrganizations"

[<CLIMutable>]
type Totals = {
    Id: string
    TotalPeople: int
    TotalOrganizations: int
}

[<CustomProjectionStream(ProjectionStreamNames.TotalPeopleAndOrganizationsStream)>]
type TotalPeopleAndOrganizationsEvents = 
    | PersonRegistered of PersonRegistered
    | OrganizationRegistered of OrganizationRegistered
    interface ICustomProjectionEvents

[<HandlesStream(ProjectionStreamNames.TotalPeopleAndOrganizationsStream)>]
type TotalPeopleAndOrganizationsProjection() =
    inherit Projection<TotalPeopleAndOrganizationsEvents>()
    interface IAmHandledBy<TotalPeopleAndOrganizationsProjectionHandler, TotalPeopleAndOrganizationsEvents>

and TotalPeopleAndOrganizationsProjectionHandler(store: INoSqlStore) =
    let TotalsId = "Totals-All"

    interface IProjectionHandler<TotalPeopleAndOrganizationsEvents> with
        member this.Handle(event, checkpoint) =
            task {
                match event with
                | TotalPeopleAndOrganizationsEvents.PersonRegistered _ ->
                    do! this.Project(fun totals -> { totals with TotalPeople = totals.TotalPeople + 1 })
                | TotalPeopleAndOrganizationsEvents.OrganizationRegistered _ ->
                    do! this.Project(fun totals -> { totals with TotalOrganizations = totals.TotalOrganizations + 1 })
            }

    member private this.Project(update: Totals -> Totals) =
        task {
            let! totals = store.LoadAsync<Totals>(TotalsId)
            let current =
                if isNull (box totals) then { Id = TotalsId; TotalPeople = 0; TotalOrganizations = 0 }
                else totals
            do! store.StoreAsync(update current)
        }
```

Conventions the generator relies on:

- The Custom Projection stream name **must start with `cp-`**.
- The cases reuse the Aggregates' event records (`PersonRegistered`, `OrganizationRegistered`).
- For every source Aggregate events DU (`PersonEvents`, `OrganizationEvents`), the Projections assembly must contain a `string` literal named `{AggregateName}Stream` (`PersonStream`, `OrganizationStream`) holding its category stream.

How the JavaScript projections are deployed on startup:

- A projection is **created** when no KurrentDB projection with its name (`{StreamName without cp-}CustomProjection`) exists. It's created on the V1 projections engine: V2 is still experimental in KurrentDB, and the engine can only be chosen at creation.
- An existing projection is **left alone** when its stored definition (read over the KurrentDB HTTP API, with the address, credentials and TLS settings of `KurrentDB:ConnectionString`) is the code's. A Faulted one, or one with emit disabled, gets its definition re-submitted (which restarts it), unless its query changed: then it's relinked, Faulted or not; so does one whose definition can't be read, with a warning.
- A **changed definition** (e.g. a new event case) is **relinked**: the projection is stopped, its `cp-` stream soft-deleted (only the links go; the events stay in their streams), its query updated, and it's reset and started, so it links the whole history of its source streams again (`Custom projection … RELINKED`).
- A projection the code **no longer defines** (removed, or renamed: a new stream name is a new projection) is stopped, deleted over the HTTP API (the gRPC client can't delete projections) and its `cp-` stream soft-deleted (`Custom projection … DELETED`), also when the application no longer defines any.
- An application only ever deletes the projections it created itself, which it records in the stream `RosettaCustomProjections-{owner}`: never another service's on the same KurrentDB, nor a hand-made one. The owner is `KurrentDB:CustomProjectionsOwner`, else the host's `ApplicationName`, else the entry assembly's name. Projections left behind by renames before the application kept that record stay: delete those by hand.
- A Rosetta Projection reading a `cp-` stream is **rebuilt** when it starts if its checkpoint is in links that were deleted, or past the stream's end (another stream than it was built from): its `IProjectInto` read models are emptied and its checkpoint reset, as when its `[<ProjectionVersion>]` goes up (`Projection … is REBUILT`). Keep these Projections in the application that defines the Custom Projection (there the Custom Projections are deployed before the Projections start), and bump their `[<ProjectionVersion>]` when renaming the `cp-` stream: a new stream that already holds as many links as the old checkpoint can't be told apart.

---

## 🔁 Evolving events: upcasting and unknown events

An event is stored under the **name of its record type**, and read back into the DU case whose record has that name. Changing a record would therefore leave the events already in KurrentDB unreadable, unless you use one of these:

| The record… | Old events stay readable with |
|---|---|
| gains a field | nothing: older events read it as its default (`null`, `0`, `None`) |
| loses a field | nothing: the stored value is ignored |
| is renamed | `[<EventType("OldName")>]` on the renamed record |
| renames, retypes or splits fields, or is renamed without an `[<EventType>]` | an upcaster |

### The stored format

An event's data is its record as plain JSON (System.Text.Json), and its event type names the record it's stored under (Rosetta writes no metadata), so the events don't depend on F#: a C# service can read them into C# records. F# options are written as their value, or `null` for `None`. DUs inside a record keep the `{"Case": …, "Fields": […]}` shape, so they're F#-only.

### Stable event type names

`[<EventType>]` fixes the name a record is stored under (and that Custom Projections link it by), so the record type can be renamed freely:

```fsharp
open SI.Rosetta.Common

[<EventType("PersonRegistered")>]   // the name its events were stored under
type PersonSignedUp = { Id: string; Name: string }
```

Keep the name once events are stored. To make every rename safe from the start, give each event record an `[<EventType>]` with its current name. Two cases of one DU can't share a name: reading that DU fails with an error naming them.

### Upcasters

An **upcaster** rewrites old events, as they're read, into the shape the current DU expects:

```fsharp
open SI.Rosetta.Common   // where IEventUpcaster lives, so a Published Language project can hold its upcasters

/// Older events were PersonCreated, with FullName for Name
type PersonCreatedUpcaster() =
    interface IEventUpcaster with
        member _.Upcast(ev) =
            match ev.TypeName with
            | "PersonCreated" -> { ev.RenameField("FullName", "Name") with TypeName = "PersonRegistered" }
            | _ -> ev

services.AddSingleton<IEventUpcaster, PersonCreatedUpcaster>()
```

`ev.Data` is the record as a System.Text.Json `JsonObject`, parsed for each event read, so an upcaster may change it in place. `RenameField` covers the common case. For other changes, use the `JsonObject` API directly: a JSON node belongs to one object, so remove it (or `DeepClone` it) before adding it under another name.

- Register them in **every service that reads the events**: the Aggregates service rebuilds Aggregates from their stored events, too. Register them as singletons: one instance serves every Projection and command at once, so keep them stateless.
- `TypeName` is the name the event is stored under (its record's `[<EventType>]` name, or the record type's name), and the upcaster returns the name of the record it should be read as.
- Every event read from KurrentDB, by Aggregates and Projections alike, goes through every registered upcaster, **in registration order**, each getting the previous one's output. So register a chain oldest step first (v1→v2 before v2→v3), or upcast every old shape of an event straight to the current one in a single upcaster, which doesn't depend on order. Only the reading side changes: the stored events stay as they were written.
- An event whose record type the DU has no case for (even after upcasting) throws an `UnknownEventException` that names the event, its stream and its number.
- An **Aggregate** always fails on such an event: rebuilding its state without it would be wrong.
- A **Projection** stops on it, unless it's marked `[<SkipUnknownEvents>]`. Then it logs the event (a warning the first time per event type) and moves past it. Use that for Projections that may see events added to the domain before they handle them:

```fsharp
[<SkipUnknownEvents>]
[<HandlesStream(ProjectionStreamNames.PersonStream)>]
type PersonProjection() =
    inherit Projection<PersonEvents>()
    interface IAmHandledBy<PersonProjectionHandler, PersonEvents>
```

---

## 📈 Observability

Rosetta traces and measures commands and projections with .NET's own `ActivitySource` and `Meter`, both named **`SI.Rosetta`**. It records nothing, and costs next to nothing, until your application listens. To export them with OpenTelemetry (packages `OpenTelemetry.Extensions.Hosting` and an exporter, e.g. `OpenTelemetry.Exporter.OpenTelemetryProtocol`):

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("SI.Rosetta").AddOtlpExporter())
    .WithMetrics(metrics => metrics.AddMeter("SI.Rosetta").AddOtlpExporter());
```

```fsharp
builder.Services
    .AddOpenTelemetry()
    .WithTracing(fun tracing -> tracing.AddSource("SI.Rosetta").AddOtlpExporter() |> ignore)
    .WithMetrics(fun metrics -> metrics.AddMeter("SI.Rosetta").AddOtlpExporter() |> ignore) |> ignore
```

**Traces**

| Span | Kind | Tags |
|---|---|---|
| `{Aggregate} {Command}`, e.g. `Person RegisterPerson` | Internal | `rosetta.aggregate`, `rosetta.aggregate.id`, `rosetta.command`, `rosetta.events` (stored), `rosetta.outcome` (`handled`, `rejected`, `failed`), `rosetta.domain_error` |
| `{Projection} {Event}`, e.g. `Person PersonRegistered` | Consumer | `rosetta.projection`, `rosetta.stream`, `rosetta.event`, `rosetta.checkpoint`, `rosetta.outcome` (`skipped`) |
| `{Policy} {Event}`, e.g. `Voucher ReservationMade` | Consumer | `rosetta.policy`, `rosetta.stream`, `rosetta.event`, `rosetta.outcome` (`handled`, `skipped`, `parked`) |
| `{Aggregate} {EventType} publish`, e.g. `Person PersonRegistered publish` | Producer | `rosetta.aggregate`, `rosetta.aggregate.id`, `rosetta.event`, `rosetta.outbox.event.id`, `rosetta.event.case` (the union case, once decoded) |

A command's trace (its trace and span ids) is stored in the metadata of the events it produces (KurrentDB.Client writes `$traceId` and `$spanId` on every append made inside a trace), and the projections and policies handling those events continue it, as does the Outbox publisher for its PublishedEvents. So one trace runs from the request, through the command, to every read model it updates and every command a policy gives for it, even across services. A rejected command (`DomainException`), a failing projection or a parked event marks its span as an error. A conflict retried at once adds the span event `rosetta.conflict.retry` and the tag `rosetta.attempts`. Spans of your own code and of instrumented clients nest inside Rosetta's.

**Metrics**

| Instrument | Unit | Tags |
|---|---|---|
| `rosetta.commands` | `{command}` | `rosetta.aggregate`, `rosetta.command`, `rosetta.outcome` |
| `rosetta.command.duration` | `s` | `rosetta.aggregate`, `rosetta.command` |
| `rosetta.events.stored` | `{event}` | `rosetta.aggregate` |
| `rosetta.outbox.events` | `{event}` | `rosetta.aggregate` |
| `rosetta.outbox.published` | `{event}` | `rosetta.aggregate`, `rosetta.outcome` (`published`, `failed`, `undecodable`) |
| `rosetta.conflicts.retried` | `{retry}` | `rosetta.aggregate` (a command) or `rosetta.projection` (an event): conflicts retried at once |
| `rosetta.projection.events` | `{event}` | `rosetta.projection`, `rosetta.outcome` (`handled`, `failed`, `skipped`) |
| `rosetta.projection.event.duration` | `s` | `rosetta.projection` |
| `rosetta.projection.resubscriptions` | `{resubscription}` | `rosetta.projection` |
| `rosetta.projection.faults` | `{fault}` | `rosetta.projection`, `rosetta.state` (`faulted`, `stopped`) |
| `rosetta.projections.unhealthy` (gauge) | `{projection}` | `rosetta.projection`, `rosetta.state`: 1 per Faulted or Stopped Projection, 0 for the others |
| `rosetta.policy.events` | `{event}` | `rosetta.policy`, `rosetta.outcome` (`handled`, `skipped`, `parked`) |
| `rosetta.policy.event.duration` | `s` | `rosetta.policy` |
| `rosetta.policy.parked` | `{event}` | `rosetta.policy` |
| `rosetta.policy.resubscriptions` | `{resubscription}` | `rosetta.policy` |
| `rosetta.policy.faults` | `{fault}` | `rosetta.policy` |
| `rosetta.policy.replays` | `{replay}` | `rosetta.policy`, `rosetta.outcome` (`replayed`, `failed`) |
| `rosetta.policy.parked_events` (gauge) | `{event}` | `rosetta.policy`: the events parked for it now, by any instance, until they're replayed |
| `rosetta.policies.unhealthy` (gauge) | `{policy}` | `rosetta.policy`, `rosetta.state`: 1 per Faulted Policy, 0 for the others |

**Logs** still go through `ILogger`, configured by your application as before. With OpenTelemetry logging (`builder.Logging.AddOpenTelemetry(…)`), every entry written during a command or a projection also carries its trace and span ids.

---

## 🧪 Testing

The TestKits are built for **xUnit v3**. A test project that uses them references `xunit.v3` and is an executable:

```xml
<PropertyGroup>
  <OutputType>Exe</OutputType>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="xunit.v3" Version="4.0.3" />
  <PackageReference Include="SI.Rosetta.Aggregates.TestKit" Version="..." />
</ItemGroup>
```

xUnit v3 runs on the Microsoft Testing Platform. With the .NET 11 SDK, `dotnet test` only runs it after you opt in from `global.json`:

```json
{ "test": { "runner": "Microsoft.Testing.Platform" } }
```

### Aggregates

```fsharp
type PersonTests() =
    inherit TestKitBase<PersonAggregateHandler>()

    [<Fact>]
    member this.``Should change the name``() =
        task {
            this.Given(PersonEvents.Registered { Id = "People-1"; Name = "John" })
            this.When(PersonCommands.ChangeName { Id = "People-1"; Name = "Johnny" })
            do! this.Then(PersonEvents.NameChanged { Id = "People-1"; OldName = "John"; NewName = "Johnny" })
        }

    [<Fact>]
    member this.``Should fail for a missing Person``() =
        task {
            this.Given()
            this.When(PersonCommands.ChangeName { Id = "People-1"; Name = "Johnny" })
            do! this.ThenError("PersonDoesNotExist")
        }
```

- `Then(producedEvents)`, `Then(producedEvents, publishedEvents)`, `ThenNoEvents()` and `ThenError(name)` are available; a test that never calls one of them fails.
- The Handler must take a single repository constructor argument, and every command record needs an `Id: string`.
- `ThenError` matches `DomainException.Named(name, …)`.

### Projections

```fsharp
type PersonProjectionTests() =
    inherit TestKitBase<PersonProjection, PersonProjectionHandler, PersonEvents>()

    [<Fact>]
    member this.``Should project the renamed Person``() =
        task {
            do! this.Given(
                    PersonEvents.Registered { Id = "People-1"; Name = "John" },
                    PersonEvents.NameChanged { Id = "People-1"; OldName = "John"; NewName = "Johnny" })
            do! this.Then({ Id = "People-1"; Name = "Johnny" } : Person)
        }
```

- Override `ConfigureServices` to register additional dependencies, or the other Handlers of a Projection with several `IAmHandledBy<…>`.
- The Test Kit's in-memory store is both `INoSqlStore` and `ISqlStore`, so [PostgreSQL](#-example-postgresql-projection) Handlers are tested the same way, without a database.
- It commits each event as the real stores do, and delivers the Given events one at a time, in order.

### Policies

```fsharp
type VoucherPolicyTests() =
    inherit TestKitBase<VoucherPolicy, VoucherPolicyHandler, ReservationEvents>()
    let Bus = new FakeBus()   // Rebus.TestHelpers: an IBus that records what it's sent

    override this.ConfigureServices(services) =
        services.AddSingleton<IBus>(Bus).AddSingleton<VoucherSettings>({ MinimumGuests = 8 }) |> ignore

    [<Fact>]
    member this.``A group's reservation earns a voucher``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-42"; Guests = 10; Email = "ada@example.com" })

            let sent = Assert.Single(Bus.Events.OfType<MessageSentToSelf>())
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-42"; Reservation = "Reservations-42"; Email = "ada@example.com" } :> obj, sent.CommandMessage)
        }
```

- `Given(events…)` hands the events to every handler the Policy declares, in order, each resolved from DI as Rosetta does; the test asserts on the services it registered in `ConfigureServices`. `Origins` has the origin of each event (its `CommandId`s).
- Neither KurrentDB nor a subscription takes part.

### Upcasters

The Aggregates and Projections TestKits take the current events DU only: they test the domain model as it is now. An upcaster turns an older version's events into exactly those events, so it's tested on its own, with `UpcastingTestKitBase` (`SI.Rosetta.TestKit.Upcasting`, which comes with either TestKit). `Given` events are encoded as they're stored and read back through the upcasters registered in `ConfigureServices`, as Rosetta reads events from KurrentDB. `Then` lists the events of the current DU they must be read as.

To write an event as an older version of the domain did, declare its old shape in the test project. The record type name is what's stored, so it must be the old name:

```fsharp
open SI.Rosetta.TestKit

/// PersonRegistered as the previous version wrote it
type PersonCreated = { Id: string; FullName: string }

[<RequireQualifiedAccess>]
type OldPersonEvents =
    | Created of PersonCreated
    interface IAggregateEvents

type PersonUpcastingTests() =
    inherit UpcastingTestKitBase<PersonEvents>()

    override this.ConfigureServices(services) =
        services.AddSingleton<IEventUpcaster, PersonCreatedUpcaster>() |> ignore

    [<Fact>]
    member this.``PersonCreated is read as PersonRegistered``() =
        this.Given(OldPersonEvents.Created { Id = "People-1"; FullName = "John" })
        this.Then(PersonEvents.Registered { Id = "People-1"; Name = "John" })
```

- `Given` takes events of any DU, so a test can also check that current events pass the upcasters unchanged.
- An event that still has no case after the upcasters throws `UnknownEventException`.

---

## 🔌 Extending Rosetta

Rosetta is opinionated in its choice of technologies, but every store sits behind a small interface, so another event store or database can be plugged in. Implementations are welcome as contributions.

```fsharp
//Implementing the db for Aggregates (either to save the entire AggregateState all at once or to save the produced Events for Event Sourcing purposes)
type IAggregateRepository =
    // Throws ConcurrencyException (SI.Rosetta.Common) when another write came first: the handler runs the command again
    abstract member StoreAsync<'TAggregateState
            when 'TAggregateState :> IAggregateState> :
            aggregate: IAggregate<'TAggregateState> -> Task
    // An event-sourced store reads the events as state.EventsType and applies them with state.Mutate
    abstract member GetAsync<'TAggregateState
            when 'TAggregateState : (new : unit -> 'TAggregateState)
            and 'TAggregateState :> IAggregateState> :
        id: string * [<Optional; DefaultParameterValue(Int64.MaxValue)>] version: int64 -> Task<Option<'TAggregateState>>

type IEventSourcedAggregateRepository = inherit IAggregateRepository // e.g. KurrentDB
type IStateBasedAggregateRepository = inherit IAggregateRepository   // e.g. RavenDB, MongoDB, PostgreSQL

//Implementing the Outbox's store: register it as a singleton IOutbox instead of calling UseOutboxWith,
//and every command records its Aggregate's PublishedEvents in it
type IOutbox =
    // Records the events it doesn't hold yet (by Id), leaves the others as they are, and returns how many it recorded
    abstract member RecordAsync: events: OutboxEvent[] -> Task<int>

//...and for UseOutboxPublisher to publish it, IOutboxRelayStore on the same object
type IOutboxRelayStore =
    abstract member TryLeaseAsync: owner: string * duration: TimeSpan * cancellationToken: CancellationToken -> Task<bool>
    abstract member UnpublishedAsync: max: int * cancellationToken: CancellationToken -> Task<OutboxEvent[]>
    abstract member MarkPublishedAsync: events: OutboxEvent[] * publishedAt: DateTime * cancellationToken: CancellationToken -> Task

//Implementing the db for Projections: the read models, the checkpoints, and a transaction per event.
//While a Projection's Handlers run, ProjectionTransaction.Current is the event's transaction: the store writes and reads in it
type IProjectionTransaction =
    inherit IAsyncDisposable                                   // disposed without committing: rolled back
    abstract member CommitAsync: checkpoint: Checkpoint -> Task // writes the checkpoint in it, and commits

type IProjectionsUnitOfWork =
    abstract member PrepareAsync: projectionType: Type * readModels: Type[] -> Task   // once per Projection at startup, with its IProjectInto types
    abstract member BeginAsync: projectionType: Type * eventType: Type -> Task<IProjectionTransaction>  // its attributes may pick the kind for the event's record type ([<ClusterWideTransaction>])
    abstract member ClearAsync: readModels: Type[] -> Task     // a rebuilt Projection's read models

//...and, when the store has conflicts of its own (a write conflict, a deadlock), IRecognizeConflicts on the same object:
//an event whose transaction fails on one is handled again at once, as on a ConcurrencyException
type IRecognizeConflicts =
    abstract member IsConflict: ex: exn -> bool                // called with each of the failure's causes

type ICheckpointStore =
    abstract member ReadAsync: id: string -> Task<Checkpoint> 
    abstract member StoreAsync: checkpoint: Checkpoint -> Task

type IProjectionsStore =   // INoSqlStore and ISqlStore are both this
    abstract member StoreAsync<'T when 'T : not struct> : doc: 'T -> Task
    abstract member StoreManyAsync<'T when 'T : not struct> : docs: 'T[] -> Task
    abstract member LoadAsync<'T when 'T : not struct> : id: obj -> Task<'T>
    abstract member LoadManyAsync<'T when 'T : not struct> : ids: obj[] -> Task<Dictionary<obj, 'T>>
    abstract member DeleteAsync<'T when 'T : not struct>: id: obj -> Task
    abstract member DeleteManyAsync<'T when 'T : not struct>: ids: obj[] -> Task
```

---

## 🛠️ Building from source

```shell
dotnet build SI.Rosetta.sln
dotnet test SI.Rosetta.sln
```

`global.json` pins the .NET 11 SDK. Every library project produces its NuGet package on build. `SI.Rosetta.Aggregates.Template` is a Visual Studio item template and is excluded from the solution build (see its own README).

`dotnet test` also runs `SI.Rosetta.IntegrationTests`, which start KurrentDB, RavenDB, MongoDB and PostgreSQL in Docker with [Testcontainers](https://dotnet.testcontainers.org/), so Docker must be running. To run only the unit tests, pass `--project SI.Rosetta.Aggregates.UnitTests`, `--project SI.Rosetta.Policies.UnitTests` or `--project SI.Rosetta.Projections.UnitTests`. CI (`.github/workflows/ci.yml`) builds and runs every test on each push to `master` and on pull requests.

---

## 🐳 Running the samples

`docker-compose.yml` starts the infrastructure the samples need, unsecured and for local development only: KurrentDB (with projections enabled) and RavenDB.

```shell
docker compose up -d     # KurrentDB UI: http://localhost:2113, RavenDB Studio: http://localhost:8080
```

Both samples read `config/appsettings.json` from their project folder. It's gitignored, so create it in `Test.Aggregates/config/` and `Test.Projections/config/`:

```json
{
  "RavenDB": { "Urls": "http://127.0.0.1:8080/", "DatabaseName": "TEST.ROSETTA" },
  "KurrentDB": { "ConnectionString": "kurrentdb://localhost:2113?tls=false" }
}
```

Test.Aggregates records its Aggregates' PublishedEvents in the [Outbox](#-outbox), so its file can also hold the optional `Outbox` section. Here the events go to RavenDB's `Outbox` collection and expire after a week:

```json
{
  "RavenDB": { "Urls": "http://127.0.0.1:8080/", "DatabaseName": "TEST.ROSETTA" },
  "KurrentDB": { "ConnectionString": "kurrentdb://localhost:2113?tls=false" },
  "Outbox": { "CollectionName": "Outbox", "EventTTLMinutes": 10080 }
}
```

```shell
dotnet run --project Test.Projections   # keeps running: projects $ce-People and the cp-TotalPeopleAndOrganizations Custom Projection
dotnet run --project Test.Aggregates    # 2nd terminal: the test page, on http://localhost:5000
```

Test.Aggregates is a small ASP.NET Core app (`--urls` changes its address). Its test page sends the Person (Event-Sourced, KurrentDB) and Organization (state-based, RavenDB) commands through their Aggregate Handlers, and logs what each command did:

- **Applied**, **NoChanges** (an idempotent repeat) or **Rejected** (a `DomainException`, by name or message);
- the Aggregate's Version before and after, the published events and the resulting state.

**Scenarios** cover every case in one click: registering, renaming and setting the height; idempotent repeats; registering an existing Id under another name; changing a Person that doesn't exist; and the same for an Organization.

The page's tables list the RavenDB documents (database `TEST.ROSETTA`), which you can also browse in RavenDB Studio. `People` and `TotalPeoples` come from the Projections, so they fill only while Test.Projections runs. `Organizations` holds the state-based Aggregate, whose Version is in the document's metadata. Organization never writes to KurrentDB, so `TotalOrganizations` stays 0. `Outbox` holds the PublishedEvents of both Aggregates: their registrations, once each however often a registration is repeated. RavenDB refuses cross-origin requests, so the page reads the documents through the app (`GET /people`, `/organizations`, `/totals`, `/outbox`).

`docker compose down` stops the containers, and `docker compose down -v` also deletes their data.

---

## 🧭 Guidelines

**Domain**

- Keep the **business rules in the Aggregate** (`Execute` and its domain methods). Aggregate Handlers only route commands to create or update, and controllers or consumers only build commands.
- **Commands are imperative, events past tense**, in the domain's language: `RegisterPerson` → `PersonRegistered`. Every DU case wraps exactly one record.
- **Make commands idempotent**: compare the command with the state, and apply nothing when it's a repeat. With the [Outbox](#-outbox), publish the events in the idempotent branch too, and let consumers dedupe on the Outbox event's `Id` (publishing is at least once).
- **Name business errors** with `DomainException.Named(name, message)`, so callers and `ThenError` can tell them apart.
- **Give Event-Sourced Aggregates category ids** (`People-1`), so `$ce-People` feeds their Projections.

**Events**

- Give every event record an **`[<EventType>]`** with its current name from the start, so it can be renamed later.
- **Never rewrite stored events.** Add fields freely; for anything else, [upcast](#upcasters) them as they're read.
- **Deploy readers before writers**: the services that read a new event (Projections) before the ones that write it (Aggregates). Otherwise a Projection stops on an event it doesn't know, unless it's marked `[<SkipUnknownEvents>]`.

**Policies**

- **A Policy for every "when this happens, do that"**, in the domain service; not in a Projection Handler.
- **Policy Handlers are idempotent**: a failing handler makes every handler of the Policy run again, from the first, and delivery is at least once. Their commands are idempotent too, with ids derived from the event.
- **Never depend on order**: retried, redelivered and replayed events come late.
- **Watch the parked events** (the gauge `rosetta.policy.parked_events`), and replay them once their cause is fixed (`ReplayParkedOnStart`).

**Projections**

- **One Projection per purpose**, declaring every read model it writes with `IProjectInto<…>`. A read model has one owner.
- **Bump `[<ProjectionVersion>]`** whenever its Handlers change what they write, and the read models are rebuilt from the stream.
- **A Projection that can be rebuilt declares what to empty**: with a version above 0 or a `cp-` stream, it needs `IProjectInto` (registration fails otherwise), or `[<RebuildWithoutClearing>]` when every Handler overwrites whole documents or rows. For large read models, rebuild side by side: write into a new read model type and switch the queries once it has caught up.
- **Handlers only write read models.** Load before updating, and handle a missing read model. Any other effect (a command, a message, an HTTP call) runs again when the event is retried, so make it idempotent and quick.
- Choose [documents or tables](#guidelines-for-postgresql-read-models) per read model: documents for screens, PostgreSQL tables for SQL analytics and reports.
- **Watch them**: add the `rosetta-projections` [health check](#projections-at-runtime), or alert on the `rosetta.projections.unhealthy` gauge. A Faulted Projection keeps the application running.

**Testing**

- Test every Aggregate with the **Aggregates Test Kit**, every Policy with the **Policies Test Kit**, every Projection with the **Projections Test Kit** (PostgreSQL ones included), and every upcaster with the **Upcasting Test Kit**. All of them run in memory.
- Leave the databases to a few integration tests: a PostgreSQL schema against its read models, a MongoDB replica set, a Custom Projection in KurrentDB.

---

## 📚 Documentation

- [Event Sourcing Concepts](https://martinfowler.com/eaaDev/EventSourcing.html)
- [Domain-Driven Design](https://dddcommunity.org/)
- [RavenDB Docs](https://ravendb.net/docs/)
- [MongoDB Docs](https://www.mongodb.com/docs/)
- [PostgreSQL Docs](https://www.postgresql.org/docs/)
- [KurrentDB Docs](https://docs.kurrent.io/)

---

## 🤝 Contributing

PRs, issues, and suggestions are welcome!  
Please follow the DDD and .NET conventions outlined in this repo.

---

## 📝 License

MIT License

---

## 💬 Questions?

Open an issue or start a discussion!

---

**Happy coding!** 🚀
