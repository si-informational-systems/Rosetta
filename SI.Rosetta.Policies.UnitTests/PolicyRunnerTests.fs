namespace SI.Rosetta.Policies.UnitTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Diagnostics.Metrics
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open Xunit
open SI.Rosetta.Common
open SI.Rosetta.Policies

/// Delivers its events once, as a subscription would, and keeps how each was settled. Drops DropsLeft times first.
/// Its replay hands Parked to the handlers and keeps how each was settled in Replayed. Calls lists what it was asked, in
/// order: "replay" and "subscribe"
type MemorySubscription(deliveries: PolicyDelivery<ReservationEvents> list) =
    member val Settled = ConcurrentQueue<PolicyOutcome>()
    member val Replayed = ConcurrentQueue<PolicyOutcome>()
    member val Calls = ConcurrentQueue<string>()
    member val DropsLeft = 0 with get, set
    member val ReplayFails = false with get, set
    member val Parked: PolicyDelivery<ReservationEvents> list = [] with get, set
    /// What the store says is parked, as ParkedCountAsync answers it
    member val ParkedInStore = 0L with get, set

    interface IPolicySubscription<ReservationEvents> with
        member this.ParkedCountAsync(_cancellationToken) = Task.FromResult this.ParkedInStore

        member this.ReplayParkedAsync(handle, _cancellationToken) =
            task {
                this.Calls.Enqueue "replay"
                if this.ReplayFails then raise (TimeoutException "KurrentDB is unavailable")
                for delivery in this.Parked do
                    let! outcome = handle delivery
                    this.Replayed.Enqueue outcome
                let parkedAgain = this.Replayed |> Seq.filter (function PolicyOutcome.Parked _ -> true | _ -> false) |> Seq.length
                return Some { Replayed = int64 this.Parked.Length; ParkedAgain = int64 parkedAgain }
            }

        member this.RunAsync(handle, subscribed, _cancellationToken) =
            task {
                this.Calls.Enqueue "subscribe"
                if this.DropsLeft > 0 then
                    this.DropsLeft <- this.DropsLeft - 1
                    failwith "KurrentDB is unavailable"
                subscribed ()
                for delivery in deliveries do
                    let! outcome = handle delivery
                    this.Settled.Enqueue outcome
            } :> Task

module Deliveries =
    let Of (stream: string) (event: ReservationEvents) : PolicyDelivery<ReservationEvents> =
        { Read = PolicyEventRead.Event event
          Origin =
            { Policy = "Voucher"
              Handler = String.Empty
              EventType = fst (EventEncoding.Encode event)
              EventId = Guid.NewGuid()
              Stream = stream
              Position = 0UL }
          Trace = ActivityContext() }

    let Made (id: string) (guests: int) =
        Of id (ReservationEvents.Made { Id = id; Guests = guests; Email = "ada@example.com" })

type PolicyRunnerTests() =
    let Statuses = PolicyStatuses()
    let Rules = GroupsEarnVouchers()
    let Bus = FakeBus()
    let Greetings = Greetings()
    let Fast = { Retries = 2; InitialDelay = TimeSpan.FromMilliseconds 1.0; MaxDelay = TimeSpan.FromMilliseconds 5.0; FailuresBeforeFaulted = 3
                 ParkedCountInterval = TimeSpan.FromMinutes 1.0 }

    let Services =
        ServiceCollection()
            .AddTransient<VoucherPolicyHandler>()
            .AddTransient<GreetByMailHandler>()
            .AddTransient<GreetByTextHandler>()
            .AddSingleton<IVoucherRules>(Rules)
            .AddSingleton<FakeBus>(Bus)
            .AddSingleton<Greetings>(Greetings)
            .BuildServiceProvider()

    let RunnerWith (policy: PolicyInfo) (policyType: Type) (retries: PolicyRetries) (subscription: IPolicySubscription<ReservationEvents>) =
        PolicyRunner<ReservationEvents>(
            policy, PolicyTypes.HandlerTypesOf policyType, Services, subscription, retries, Statuses, NullLogger.Instance)

    let RunnerOf (policyType: Type) = RunnerWith (PolicyTypes.InfoOf policyType) policyType

    /// VoucherPolicy, replaying its parked events on start
    let Replaying = RunnerWith { PolicyTypes.InfoOf typeof<VoucherPolicy> with ReplayParkedOnStart = true } typeof<VoucherPolicy>

    let Runner = RunnerOf typeof<VoucherPolicy>

    let NoSubscription = MemorySubscription([])

    interface IDisposable with
        member _.Dispose() = Services.Dispose()

    [<Fact>]
    member this.``A policy's handler is handed the event, with where it comes from``() =
        task {
            let delivery = Deliveries.Made "Reservations-1" 4

            let! outcome = (Runner Fast NoSubscription).HandleAsync(delivery, CancellationToken.None)

            Assert.Equal(PolicyOutcome.Handled, outcome)
            let command, messageId = Assert.Single(Bus.Sent)
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-1"; Reservation = "Reservations-1"; Email = "ada@example.com" } :> IAggregateCommands, command)
            let origin = Assert.Single(Bus.Attempts)
            Assert.Equal({ delivery.Origin with Handler = "VoucherPolicyHandler" }, origin)
            Assert.Equal(origin.CommandId 0, messageId)
        }

    [<Fact>]
    member this.``An event is acknowledged only once its handlers have returned``() =
        task {
            Bus.Release <- TaskCompletionSource()

            let handling = (Runner Fast NoSubscription).HandleAsync(Deliveries.Made "Reservations-1" 4, CancellationToken.None)
            do! Task.Delay 50

            Assert.False(handling.IsCompleted, "the event was settled before its handler returned")
            Bus.Release.SetResult()
            let! outcome = handling
            Assert.Equal(PolicyOutcome.Handled, outcome)
        }

    [<Fact>]
    member this.``A policy's handlers run in the order it declares them, each with its own origin``() =
        task {
            let! outcome = (RunnerOf typeof<GreetingPolicy> Fast NoSubscription).HandleAsync(Deliveries.Made "Reservations-1" 2, CancellationToken.None)

            Assert.Equal(PolicyOutcome.Handled, outcome)
            Assert.Equal<string list>([ "mail by GreetByMailHandler"; "text by GreetByTextHandler" ], List.ofSeq Greetings.Journal)
        }

    [<Fact>]
    member this.``An event a handler fails on is handled again by every handler, from the first``() =
        task {
            Greetings.TextFailuresLeft <- 1

            let! outcome = (RunnerOf typeof<GreetingPolicy> Fast NoSubscription).HandleAsync(Deliveries.Made "Reservations-1" 2, CancellationToken.None)

            Assert.Equal(PolicyOutcome.Handled, outcome)
            Assert.Equal<string list>(
                [ "mail by GreetByMailHandler"; "text failed"; "mail by GreetByMailHandler"; "text by GreetByTextHandler" ], List.ofSeq Greetings.Journal)
        }

    [<Fact>]
    member this.``An event the policy has no case for is skipped and acknowledged``() =
        task {
            let delivery = { Deliveries.Made "Reservations-1" 4 with Read = PolicyEventRead.Unknown }

            let! outcome = (Runner Fast NoSubscription).HandleAsync(delivery, CancellationToken.None)

            Assert.Equal(PolicyOutcome.Skipped, outcome)
            Assert.Equal(0, Rules.Asked)
            Assert.Empty(Bus.Attempts)
        }

    [<Fact>]
    member this.``An event whose handler keeps failing is retried, then parked, and the next event is handled``() =
        task {
            use parked = new MeterListener()
            let parkedVouchers = ref 0L
            parked.InstrumentPublished <- fun instrument listener ->
                if instrument.Meter.Name = RosettaTelemetry.Name && instrument.Name = "rosetta.policy.parked" then
                    listener.EnableMeasurementEvents instrument
            parked.SetMeasurementEventCallback<int64>(fun _ value tags _ ->
                if tags.ToArray() |> Array.exists (fun tag -> tag.Key = "rosetta.policy" && string tag.Value = "Voucher") then
                    Interlocked.Add(&parkedVouchers.contents, value) |> ignore)
            parked.Start()
            Bus.FailFor.["Reservations-1"] <- true
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4; Deliveries.Made "Reservations-2" 4 ])

            do! (Runner Fast subscription).RunAsync(CancellationToken.None)

            match List.ofSeq subscription.Settled with
            | [ PolicyOutcome.Parked error; PolicyOutcome.Handled ] -> Assert.Equal("the bus is down", error.Message)
            | settled -> failwithf "Settled %A" settled
            // The first attempt and Fast's 2 retries, each by a new handler
            Assert.Equal(3, Bus.Attempts |> Seq.filter (fun origin -> origin.Stream = "Reservations-1") |> Seq.length)
            Assert.Equal(4, Rules.Asked)
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-2"; Reservation = "Reservations-2"; Email = "ada@example.com" } :> IAggregateCommands, fst (Assert.Single(Bus.Sent)))
            Assert.Equal(1L, (Statuses.Of("Voucher", "", "")).Parked)
            Assert.True(parkedVouchers.Value >= 1L, "rosetta.policy.parked wasn't counted")
        }

    [<Fact>]
    member this.``No retries park an event at its first failure``() =
        task {
            Bus.FailuresLeft <- 1

            let! outcome = (Runner { Fast with Retries = 0 } NoSubscription).HandleAsync(Deliveries.Made "Reservations-1" 4, CancellationToken.None)

            Assert.True(outcome.IsParked)
            Assert.Single(Bus.Attempts) |> ignore
        }

    [<Fact>]
    member this.``An event that can't be read is parked at once``() =
        task {
            let delivery = { Deliveries.Made "Reservations-1" 4 with Read = PolicyEventRead.Unreadable(FormatException "Guests isn't a number") }

            let! outcome = (Runner Fast NoSubscription).HandleAsync(delivery, CancellationToken.None)

            match outcome with
            | PolicyOutcome.Parked error -> Assert.Equal("Guests isn't a number", error.Message)
            | other -> failwithf "Settled %A" other
            Assert.Equal(0, Rules.Asked)
        }

    [<Fact>]
    member this.``An event the application stops on while retrying it stays unsettled``() =
        task {
            Bus.FailFor.["Reservations-1"] <- true
            use stopping = new CancellationTokenSource()
            let runner = Runner { Fast with InitialDelay = TimeSpan.FromSeconds 10.0; MaxDelay = TimeSpan.FromSeconds 10.0 } NoSubscription

            let handling = runner.HandleAsync(Deliveries.Made "Reservations-1" 4, stopping.Token)
            while Bus.Attempts.IsEmpty do
                do! Task.Delay 5
            stopping.Cancel()

            let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> handling :> Task)
            Assert.Equal(0L, (Statuses.Of("Voucher", "", "")).Parked)
        }

    [<Fact>]
    member this.``A dropped subscription subscribes again, is Faulted when it keeps dropping, and recovers``() =
        task {
            let states = List<PolicyState>()
            use _ = Statuses.StateChanged.Subscribe(fun status -> states.Add status.State)
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4 ], DropsLeft = 3)
            let runner = Runner Fast subscription

            do! runner.RunAsync(CancellationToken.None)

            Assert.Equal<PolicyState list>([ PolicyState.Retrying; PolicyState.Faulted; PolicyState.Running ], List.ofSeq states)
            Assert.Equal(0, runner.Status.ConsecutiveFailures)
            Assert.Equal("KurrentDB is unavailable", runner.Status.LastError)
            Assert.Equal<PolicyOutcome list>([ PolicyOutcome.Handled ], List.ofSeq subscription.Settled)
        }

    [<Fact>]
    member this.``A policy that replays its parked events on start asks once, before it subscribes, and not after a drop``() =
        task {
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4 ], DropsLeft = 2)

            do! (Replaying Fast subscription).RunAsync(CancellationToken.None)

            Assert.Equal<string list>([ "replay"; "subscribe"; "subscribe"; "subscribe" ], List.ofSeq subscription.Calls)
            Assert.Equal<PolicyOutcome list>([ PolicyOutcome.Handled ], List.ofSeq subscription.Settled)
        }

    [<Fact>]
    member this.``A replayed parked event goes through the handlers, with retries, and one that still fails is parked again``() =
        task {
            let failing = Deliveries.Made "Reservations-2" 4
            let subscription = MemorySubscription([], Parked = [ Deliveries.Made "Reservations-1" 4; failing ])
            Bus.FailFor.["Reservations-2"] <- true

            do! (Replaying Fast subscription).RunAsync(CancellationToken.None)

            match List.ofSeq subscription.Replayed with
            | [ PolicyOutcome.Handled; PolicyOutcome.Parked _ ] -> ()
            | other -> failwithf "Expected the first handled and the second parked again, got %A" other
            Assert.Equal(VoucherCommands.Issue { Id = "Vouchers-1"; Reservation = "Reservations-1"; Email = "ada@example.com" } :> IAggregateCommands,
                         fst (Assert.Single(Bus.Sent)))
            // The first attempt and the 2 retries, as for a delivered event
            Assert.Equal(3, Bus.Attempts |> Seq.filter (fun origin -> origin.Stream = "Reservations-2") |> Seq.length)
        }

    [<Fact>]
    member this.``A policy counts what's parked for it in the store once it has replayed, whoever parked it``() =
        task {
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4 ], ParkedInStore = 3L)
            let runner = Replaying Fast subscription

            do! runner.RunAsync(CancellationToken.None)

            Assert.Equal(3L, runner.Status.ParkedNow)
            // Its own count of what it parked since it started is another thing
            Assert.Equal(0L, runner.Status.Parked)
        }

    [<Fact>]
    member this.``A policy that doesn't replay its parked events never asks``() =
        task {
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4 ], DropsLeft = 1)

            do! (Runner Fast subscription).RunAsync(CancellationToken.None)

            Assert.Equal<string list>([ "subscribe"; "subscribe" ], List.ofSeq subscription.Calls)
        }

    [<Fact>]
    member this.``A replay that fails doesn't keep the policy from subscribing``() =
        task {
            let subscription = MemorySubscription([ Deliveries.Made "Reservations-1" 4 ], ReplayFails = true)
            let runner = Replaying Fast subscription

            do! runner.RunAsync(CancellationToken.None)

            Assert.Equal<string list>([ "replay"; "subscribe" ], List.ofSeq subscription.Calls)
            Assert.Equal<PolicyOutcome list>([ PolicyOutcome.Handled ], List.ofSeq subscription.Settled)
            Assert.Equal(PolicyState.Running, runner.Status.State)
        }

    [<Fact>]
    member this.``The policy's span continues the event's trace, with its outcome``() =
        task {
            let stopped = ConcurrentQueue<Activity>()
            use listener =
                new ActivityListener(
                    ShouldListenTo = (fun source -> source.Name = RosettaTelemetry.Name),
                    Sample = SampleActivity<ActivityContext>(fun _ -> ActivitySamplingResult.AllDataAndRecorded),
                    ActivityStopped = (fun activity -> stopped.Enqueue activity))
            ActivitySource.AddActivityListener listener
            let command = ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded)
            let delivery = { Deliveries.Made "Reservations-1" 4 with Trace = command }

            let! _ = (Runner Fast NoSubscription).HandleAsync(delivery, CancellationToken.None)

            let span = stopped |> Seq.find (fun activity -> activity.TraceId = command.TraceId)
            Assert.Equal("Voucher ReservationMade", span.DisplayName)
            Assert.Equal(ActivityKind.Consumer, span.Kind)
            Assert.Equal(command.SpanId, span.ParentSpanId)
            Assert.Equal(box "Voucher", span.GetTagItem "rosetta.policy")
            Assert.Equal(box "ReservationMade", span.GetTagItem "rosetta.event")
            Assert.Equal(box "handled", span.GetTagItem "rosetta.outcome")
        }

type PolicyOriginTests() =
    let Origin = { Policy = "Voucher"; Handler = "VoucherPolicyHandler"; EventType = "ReservationMade"; EventId = Guid.NewGuid(); Stream = "Reservations-1"; Position = 3UL }

    [<Fact>]
    member this.``A command's id is the same every time its event is handled``() =
        Assert.Equal(Origin.CommandId 0, { Origin with Stream = Origin.Stream }.CommandId 0)

    [<Fact>]
    member this.``Each command, event, handler and policy has an id of its own``() =
        let ids =
            [ Origin.CommandId 0
              Origin.CommandId 1
              { Origin with EventId = Guid.NewGuid() }.CommandId 0
              { Origin with Handler = "LoyaltyHandler" }.CommandId 0
              { Origin with Policy = "Loyalty" }.CommandId 0 ]
        Assert.Equal(5, ids |> List.distinct |> List.length)

    [<Fact>]
    member this.``A command's id by key is the same every time the event comes, whatever goes with it``() =
        Assert.Equal(Origin.CommandId "Reservations-7", { Origin with Stream = Origin.Stream }.CommandId "Reservations-7")

    [<Fact>]
    member this.``Each key, event, handler and policy has an id of its own, and none is an index's``() =
        let ids =
            [ Origin.CommandId "Reservations-7"
              Origin.CommandId "Reservations-8"
              { Origin with EventId = Guid.NewGuid() }.CommandId "Reservations-7"
              { Origin with Handler = "LoyaltyHandler" }.CommandId "Reservations-7"
              { Origin with Policy = "Loyalty" }.CommandId "Reservations-7"
              Origin.CommandId "0"
              Origin.CommandId 0 ]
        Assert.Equal(7, ids |> List.distinct |> List.length)

type PolicyTypesTests() =
    [<Fact>]
    member this.``A policy is named after its type, without Policy, and so is its group``() =
        let info = PolicyTypes.InfoOf typeof<VoucherPolicy>
        Assert.Equal({ Name = "Voucher"; Stream = "$ce-Reservations"; Group = "Voucher"; ReplayParkedOnStart = false }, info)

    [<Fact>]
    member this.``A policy's handlers are the ones it declares, in order``() =
        Assert.Equal<Type>([ typeof<GreetByMailHandler>; typeof<GreetByTextHandler> ], PolicyTypes.HandlerTypesOf typeof<GreetingPolicy>)

    [<Fact>]
    member this.``A policy's [<ReactsTo>] can name its group``() =
        Assert.Equal("Voucher", (PolicyTypes.InfoOf typeof<VoucherTwinPolicy<int>>).Group)
        Assert.Equal("VoucherTwin", (PolicyTypes.InfoOf typeof<VoucherTwinPolicy<int>>).Name)

    [<Fact>]
    member this.``A policy's [<ReactsTo>] can replay its parked events on start``() =
        Assert.True((PolicyTypes.InfoOf typeof<ReplayingPolicy<int>>).ReplayParkedOnStart)

    [<Fact>]
    member this.``A policy without [<ReactsTo>] is refused, saying what it needs``() =
        let error = Assert.Throws<InvalidOperationException>(fun () -> PolicyTypes.InfoOf typeof<StreamlessPolicy<int>> |> ignore)
        Assert.Contains("[<ReactsTo(", error.Message)

    [<Fact>]
    member this.``A policy without a handler is refused, saying what it needs``() =
        let error = Assert.Throws<InvalidOperationException>(fun () -> PolicyTypes.InfoOf typeof<HandlerlessPolicy<int>> |> ignore)
        Assert.Contains("IAmHandledBy<Handler, ReservationEvents>", error.Message)
