---
title: Testing
description: Given/When/Then TestKits for Aggregates, Policies, Projections and upcasters, all in memory.
---

# Testing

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

## Aggregates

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

## Projections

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
- The Test Kit's in-memory store is both `INoSqlStore` and `ISqlStore`, so [PostgreSQL](postgresql.md) Handlers are tested the same way, without a database.
- It commits each event as the real stores do, and delivers the Given events one at a time, in order.

## Policies

`SI.Rosetta.Policies.TestKit`: the events a [Policy](policies.md) reacts to go to its handlers, and the test checks what
they did through the services it gave them: a fake bus, as the Projections TestKit's tests check its store.

```fsharp
open System.Linq
open Rebus.Bus
open Rebus.Messages
open Rebus.TestHelpers          // FakeBus: an IBus that records what it's sent
open Rebus.TestHelpers.Events
open SI.Rosetta.Policies.TestKit

type VoucherPolicyTests() =
    inherit TestKitBase<VoucherPolicy, VoucherPolicyHandler, ReservationEvents>()
    let Bus = new FakeBus()

    override this.ConfigureServices(services) =
        services.AddSingleton<IBus>(Bus).AddSingleton<VoucherSettings>({ MinimumGuests = 8 }) |> ignore

    [<Fact>]
    member this.``A group's reservation earns a voucher``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-42"; Guests = 10; Email = "ada@example.com" })

            let sent = Assert.Single(Bus.Events.OfType<MessageSentToSelf>())
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-42"; Reservation = "Reservations-42"; Email = "ada@example.com" } :> obj, sent.CommandMessage)
            Assert.Equal(string (this.Origins.[0].CommandId "Vouchers-42"), sent.OptionalHeaders.[Headers.MessageId])
        }

    [<Fact>]
    member this.``A couple's reservation earns none``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-42"; Guests = 2; Email = "ada@example.com" })

            Assert.Empty(Bus.Events)
        }
```

- `Given(events…)` hands the events to the handlers one at a time, in order, each to every handler the Policy
  declares, in their order, resolved from DI in a scope of its own, as Rosetta does. A handler that throws fails it with
  its exception.
- Override `ConfigureServices` to register the handler's dependencies (fakes to assert on), and the Policy's other
  handlers, as for a Projection with several `IAmHandledBy`. `Services` is the provider they come from.
- `Origins` lists the `PolicyOrigin` the handler was handed with each event: its `EventId`, and the `CommandId`s it
  gives. The origin's `Stream` is the event record's `Id`, and its `Position` counts the Given events of that stream.
- Neither KurrentDB nor a subscription takes part. A handler of another Policy, or a Policy without `[<ReactsTo>]`,
  makes the test invalid.

## Upcasters

The Aggregates, Policies and Projections TestKits take the current events DU only: they test the domain model as it is now. An upcaster turns an older version's events into exactly those events, so it's tested on its own, with `UpcastingTestKitBase` (`SI.Rosetta.TestKit.Upcasting`, which comes with the Aggregates and Projections TestKits). `Given` events are encoded as they're stored and read back through the upcasters registered in `ConfigureServices`, as Rosetta reads events from KurrentDB. `Then` lists the events of the current DU they must be read as.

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