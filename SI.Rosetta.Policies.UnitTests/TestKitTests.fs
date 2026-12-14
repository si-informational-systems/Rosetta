namespace SI.Rosetta.Policies.UnitTests

open System
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Xunit
open Xunit.Sdk
open SI.Rosetta.Common
open SI.Rosetta.Policies
open SI.Rosetta.Policies.TestKit

/// The TestKit as an application uses it: a fake bus, asserted on
type VoucherPolicyTests() =
    inherit TestKitBase<VoucherPolicy, VoucherPolicyHandler, ReservationEvents>()
    let Bus = FakeBus()

    override this.ConfigureServices(services) =
        services.AddSingleton<IVoucherRules, GroupsEarnVouchers>().AddSingleton<FakeBus>(Bus) |> ignore

    [<Fact>]
    member this.``A group's reservation earns a voucher``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-1"; Guests = 4; Email = "ada@example.com" })

            let command, messageId = Assert.Single(Bus.Sent)
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-1"; Reservation = "Reservations-1"; Email = "ada@example.com" } :> IAggregateCommands, command)
            Assert.Equal(this.Origins.[0].CommandId 0, messageId)
        }

    [<Fact>]
    member this.``A couple's reservation earns none``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-1"; Guests = 2; Email = "ada@example.com" })

            Assert.Empty(Bus.Sent)
        }

    [<Fact>]
    member this.``The events are handled one at a time, in order``() =
        task {
            do! this.Given(
                    ReservationEvents.Made { Id = "Reservations-1"; Guests = 4; Email = "ada@example.com" },
                    ReservationEvents.Cancelled { Id = "Reservations-1" })

            let expected: IAggregateCommands list =
                [ VoucherCommands.Issue { Id = "Vouchers-1"; Reservation = "Reservations-1"; Email = "ada@example.com" }
                  VoucherCommands.Revoke { Id = "Vouchers-1"; Reservation = "Reservations-1" } ]
            Assert.Equal<IAggregateCommands list>(expected, Bus.Sent |> Seq.map fst |> List.ofSeq)
        }

/// A policy with two handlers: the other one comes from ConfigureServices, as in the Projections TestKit
type GreetingPolicyTests() =
    inherit TestKitBase<GreetingPolicy, GreetByMailHandler, ReservationEvents>()
    let Greetings = Greetings()

    override this.ConfigureServices(services) =
        services.AddSingleton<Greetings>(Greetings).AddTransient<GreetByTextHandler>() |> ignore

    [<Fact>]
    member this.``Every handler the policy declares handles the event, in order``() =
        task {
            do! this.Given(ReservationEvents.Made { Id = "Reservations-1"; Guests = 2; Email = "ada@example.com" })

            Assert.Equal<string list>([ "mail by GreetByMailHandler"; "text by GreetByTextHandler" ], List.ofSeq Greetings.Journal)
        }

    [<Fact>]
    member this.``A handler's failure fails Given``() =
        task {
            Greetings.TextFailuresLeft <- 1

            let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> this.Given(ReservationEvents.Cancelled { Id = "Reservations-1" }))

            Assert.Equal("the SMS gateway is down", error.Message)
        }

    [<Fact>]
    member this.``Each event's origin names its stream after its Id, and counts its position in it``() =
        task {
            do! this.Given(
                    ReservationEvents.Made { Id = "Reservations-1"; Guests = 2; Email = "ada@example.com" },
                    ReservationEvents.Made { Id = "Reservations-2"; Guests = 2; Email = "grace@example.com" },
                    ReservationEvents.Cancelled { Id = "Reservations-1" })

            Assert.Equal<(string * uint64) list>(
                [ "Reservations-1", 0UL; "Reservations-2", 0UL; "Reservations-1", 1UL ],
                this.Origins |> Seq.map (fun origin -> origin.Stream, origin.Position) |> List.ofSeq)
            let origin = this.Origins.[2]
            Assert.Equal(("Greeting", "GreetByMailHandler", "ReservationCancelled"), (origin.Policy, origin.Handler, origin.EventType))
        }

/// A handler the policy doesn't declare
type MisdeclaredKit() =
    inherit TestKitBase<VoucherPolicy, GreetByMailHandler, ReservationEvents>()

type TestKitTests() =
    [<Fact>]
    member this.``A handler the policy doesn't declare makes the test invalid``() =
        task {
            let kit = new MisdeclaredKit()

            let! error = Assert.ThrowsAsync<XunitException>(fun () -> kit.Given(ReservationEvents.Cancelled { Id = "Reservations-1" }))

            Assert.Contains("[TEST INVALID] VoucherPolicy doesn't declare IAmHandledBy<GreetByMailHandler, ReservationEvents>", error.Message)
            do! (kit :> IAsyncDisposable).DisposeAsync()
        }
