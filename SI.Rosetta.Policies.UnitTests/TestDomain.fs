namespace SI.Rosetta.Policies.UnitTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open SI.Rosetta.Common
open SI.Rosetta.Policies

type ReservationMade = { Id: string; Guests: int; Email: string }
type ReservationCancelled = { Id: string }

[<RequireQualifiedAccess>]
type ReservationEvents =
    | Made of ReservationMade
    | Cancelled of ReservationCancelled
    interface IAggregateEvents

type IssueVoucher = { Id: string; Reservation: string; Email: string }
type RevokeVoucher = { Id: string; Reservation: string }

[<RequireQualifiedAccess>]
type VoucherCommands =
    | Issue of IssueVoucher
    | Revoke of RevokeVoucher
    interface IAggregateCommands

/// Which reservations earn a voucher: a service the handler takes from DI
type IVoucherRules =
    abstract member EarnsVoucher: guests: int -> bool

/// Groups of 4 or more; counts how often it was asked, so a test can see the handler run again
type GroupsEarnVouchers() =
    let mutable asked = 0
    member this.Asked = asked
    interface IVoucherRules with
        member this.EarnsVoucher(guests) =
            Interlocked.Increment(&asked) |> ignore
            guests >= 4

/// A bus in memory: keeps what it was sent. Fails while FailuresLeft says so, or for the streams in FailFor, keeping each
/// attempt; waits for Release when it's set
type FakeBus() =
    member val Sent = ConcurrentQueue<IAggregateCommands * Guid>()
    member val Attempts = ConcurrentQueue<PolicyOrigin>()
    member val FailuresLeft = 0 with get, set
    member val FailFor = ConcurrentDictionary<string, bool>()
    member val Release: TaskCompletionSource = null with get, set

    member this.SendAsync(command: IAggregateCommands, messageId: Guid, origin: PolicyOrigin) : Task =
        task {
            this.Attempts.Enqueue origin
            if not (isNull this.Release) then
                do! this.Release.Task
            if this.FailFor.ContainsKey origin.Stream then
                failwith "the bus is down"
            if this.FailuresLeft > 0 then
                this.FailuresLeft <- this.FailuresLeft - 1
                failwith "the bus is down"
            this.Sent.Enqueue((command, messageId))
        }

/// A voucher for every group's reservation, revoked when it's cancelled
[<ReactsTo("$ce-Reservations")>]
type VoucherPolicy() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>

and VoucherPolicyHandler(rules: IVoucherRules, bus: FakeBus) =
    let VoucherOf (reservation: string) = reservation.Replace("Reservations-", "Vouchers-")

    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(event, origin) =
            task {
                match event with
                | ReservationEvents.Made made when rules.EarnsVoucher made.Guests ->
                    do! bus.SendAsync(VoucherCommands.Issue { Id = VoucherOf made.Id; Reservation = made.Id; Email = made.Email }, origin.CommandId 0, origin)
                | ReservationEvents.Made _ -> ()
                | ReservationEvents.Cancelled cancelled ->
                    do! bus.SendAsync(VoucherCommands.Revoke { Id = VoucherOf cancelled.Id; Reservation = cancelled.Id }, origin.CommandId 0, origin)
            } :> Task

/// What the greeting handlers did, in order
type Greetings() =
    member val Journal = ConcurrentQueue<string>()
    member val TextFailuresLeft = 0 with get, set

/// Two handlers: mail first, then a text message
[<ReactsTo("$ce-Reservations")>]
type GreetingPolicy() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<GreetByMailHandler, ReservationEvents>
    interface IAmHandledBy<GreetByTextHandler, ReservationEvents>

and GreetByMailHandler(greetings: Greetings) =
    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(_event, origin) =
            greetings.Journal.Enqueue(sprintf "mail by %s" origin.Handler)
            Task.CompletedTask

and GreetByTextHandler(greetings: Greetings) =
    interface IPolicyHandler<ReservationEvents> with
        member this.Handle(_event, origin) =
            if greetings.TextFailuresLeft > 0 then
                greetings.TextFailuresLeft <- greetings.TextFailuresLeft - 1
                greetings.Journal.Enqueue "text failed"
                raise (InvalidOperationException "the SMS gateway is down")
            greetings.Journal.Enqueue(sprintf "text by %s" origin.Handler)
            Task.CompletedTask

/// No [<ReactsTo>]. Generic, so assembly scanning (which skips open generic types) doesn't find it
type StreamlessPolicy<'T>() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>

/// No handler. Generic, so assembly scanning doesn't find it
[<ReactsTo("$ce-Reservations", Group = "Handlerless")>]
type HandlerlessPolicy<'T>() =
    inherit Policy<ReservationEvents>()

/// Replays its parked events on start. Generic, so assembly scanning doesn't find it
[<ReactsTo("$ce-Reservations", Group = "Replaying", ReplayParkedOnStart = true)>]
type ReplayingPolicy<'T>() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>

/// In VoucherPolicy's group of its stream. Generic, so assembly scanning doesn't find it
[<ReactsTo("$ce-Reservations", Group = "Voucher")>]
type VoucherTwinPolicy<'T>() =
    inherit Policy<ReservationEvents>()
    interface IAmHandledBy<VoucherPolicyHandler, ReservationEvents>
