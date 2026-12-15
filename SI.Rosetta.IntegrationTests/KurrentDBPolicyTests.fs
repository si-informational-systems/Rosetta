namespace SI.Rosetta.IntegrationTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open KurrentDB.Client
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging.Abstractions
open Xunit
open SI.Rosetta.Aggregates
open SI.Rosetta.Aggregates.HostBuilder
open SI.Rosetta.Common
open SI.Rosetta.Policies
open SI.Rosetta.Policies.HostBuilder
open SI.Rosetta.Policies.KurrentDB

/// What RecordingParcelHandler was handed. Fails for the streams in FailFor; waits for Release when it's set
type ParcelReactions() =
    member val Handled = ConcurrentQueue<ParcelEvents * PolicyOrigin>()
    member val Attempts = ConcurrentQueue<PolicyOrigin>()
    member val FailFor = ConcurrentDictionary<string, bool>()
    member val Release: TaskCompletionSource = null with get, set

/// Run directly by KurrentDBPolicyTests, on streams of its own
[<ReactsTo(ParcelStreams.Parcels, Group = "Recorded")>]
type RecordedParcelPolicy() =
    inherit Policy<ParcelEvents>()
    interface IAmHandledBy<RecordingParcelHandler, ParcelEvents>

and RecordingParcelHandler(reactions: ParcelReactions) =
    interface IPolicyHandler<ParcelEvents> with
        member this.Handle(event, origin) =
            task {
                reactions.Attempts.Enqueue origin
                if not (isNull reactions.Release) then
                    do! reactions.Release.Task
                if reactions.FailFor.ContainsKey origin.Stream then
                    failwith "the bus is down"
                reactions.Handled.Enqueue((event, origin))
            } :> Task

/// Run by the hosts of KurrentDBPolicyTests' replay test, on a category of its own
[<ReactsTo("$ce-ReplayedParcels", ReplayParkedOnStart = true)>]
type ReplayedParcelPolicy() =
    inherit Policy<ParcelEvents>()
    interface IAmHandledBy<RecordingParcelHandler, ParcelEvents>

/// Forwards the parcels registered for Linus to Margaret, on the Parcel Aggregate, in this process
[<ReactsTo(ParcelStreams.Parcels)>]
type ForwardingPolicy() =
    inherit Policy<ParcelEvents>()
    interface IAmHandledBy<ForwardingPolicyHandler, ParcelEvents>

and ForwardingPolicyHandler(parcels: IParcelAggregateHandler) =
    interface IPolicyHandler<ParcelEvents> with
        member this.Handle(event, _origin) =
            task {
                match event with
                | ParcelEvents.Registered registered when registered.Recipient = "Linus" ->
                    do! parcels.ExecuteAsync(ParcelCommands.Readdress { Id = registered.Id; Recipient = "Margaret" })
                | _ -> ()
            } :> Task

type KurrentDBPolicyTests(databases: Databases) =
    let Reactions = ParcelReactions()
    let Statuses = PolicyStatuses()
    // A category of its own, so the policy's group starts where this test does
    let Category = sprintf "PolicyParcels%s" (Guid.NewGuid().ToString("N"))
    let Stream = sprintf "$ce-%s" Category
    let Policy = { Name = "Recorded"; Stream = Stream; Group = "Recorded"; ReplayParkedOnStart = false }
    let Subscriptions = new KurrentDBPersistentSubscriptionsClient(KurrentDBClientSettings.Create databases.KurrentDBConnectionString)
    let Retries =
        { PolicyRetries.Default with
            Retries = 2; InitialDelay = TimeSpan.FromMilliseconds 10.0; MaxDelay = TimeSpan.FromMilliseconds 50.0
            ParkedCountInterval = TimeSpan.FromMilliseconds 100.0 }

    let Services =
        ServiceCollection()
            .AddTransient<RecordingParcelHandler>()
            .AddSingleton<ParcelReactions>(Reactions)
            .BuildServiceProvider()

    let Subscription () =
        KurrentDBPolicySubscription<ParcelEvents>(databases.KurrentDBClient, Subscriptions, Seq.empty, Policy, NullLogger.Instance)
        :> IPolicySubscription<ParcelEvents>

    let RunnerOn (subscription: IPolicySubscription<ParcelEvents>) =
        PolicyRunner<ParcelEvents>(
            Policy, PolicyTypes.HandlerTypesOf typeof<RecordedParcelPolicy>, Services, subscription, Retries, Statuses, NullLogger.Instance)

    let Runner () = RunnerOn (Subscription ())

    /// What a start with ReplayParkedOnStart does before subscribing: the parked events through the runner's handling
    let Replay (cancellationToken: CancellationToken) =
        let subscription = Subscription ()
        let runner = RunnerOn subscription
        subscription.ReplayParkedAsync((fun delivery -> runner.HandleAsync(delivery, cancellationToken)), cancellationToken)

    let ParkedStream = sprintf "$persistentsubscription-%s::Recorded-parked" Stream

    /// KurrentDB's count of the group's parked events
    let ParkedCount () =
        task {
            let! info = Subscriptions.GetInfoToStreamAsync(Stream, "Recorded")
            return info.Stats.ParkedMessageCount
        }

    /// The streams of the events the group's parked stream holds now, in order
    let ParkedStreams () =
        task {
            let read = databases.KurrentDBClient.ReadStreamAsync(Direction.Forwards, ParkedStream, StreamPosition.Start, resolveLinkTos = true)
            match! read.ReadState with
            | ReadState.StreamNotFound -> return []
            | _ ->
                let! events = read |> FSharp.Control.TaskSeq.toListAsync
                return events |> List.map (fun e -> e.Event.EventStreamId)
        }

    /// Runs the policy until canceled, once it's subscribed
    let Start (cancellationToken: CancellationToken) =
        task {
            let runner = Runner ()
            let running = runner.RunAsync(cancellationToken)
            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy is subscribed" (fun () ->
                    task {
                        if running.IsFaulted then running.Wait()
                        return runner.Status.State = PolicyState.Running
                    })
            return running
        }

    let Register (id: string) (recipient: string) =
        task {
            let event = Events.Known (ParcelEvents.Registered { Id = id; Recipient = recipient })
            let! _ = databases.KurrentDBClient.AppendToStreamAsync(id, StreamState.Any, [ event ])
            return event.EventId.ToGuid()
        }

    let Linked (count: int) =
        task {
            let read = databases.KurrentDBClient.ReadStreamAsync(Direction.Forwards, Stream, StreamPosition.Start)
            match! read.ReadState with
            | ReadState.StreamNotFound -> return false
            | _ ->
                let! events = read |> FSharp.Control.TaskSeq.toListAsync
                return events.Length >= count
        }

    let HandledFor (id: string) =
        Reactions.Handled |> Seq.filter (fun (_, origin) -> origin.Stream = id) |> Seq.toList

    /// A parcel registered on each stream, which the policy fails on every time, so KurrentDB parks it; then the policy
    /// stops, as an application does before its next start replays them
    let Park (ids: string list) =
        task {
            for id in ids do Reactions.FailFor.[id] <- true
            use cancellation = new CancellationTokenSource()
            let! running = Start cancellation.Token
            for id in ids do
                let! _ = Register id "Linus"
                ()
            do! Eventually (TimeSpan.FromSeconds 30.0) "KurrentDB holds the parked events" (fun () ->
                    task {
                        let! parked = ParkedCount ()
                        return parked = int64 ids.Length
                    })
            cancellation.Cancel()
            do! running
        }

    interface IDisposable with
        member _.Dispose() =
            Services.Dispose()
            Subscriptions.Dispose()

    [<Fact>]
    member this.``A policy reacts to the events stored once its group exists, and not to the ones before``() =
        task {
            let before = sprintf "%s-1" Category
            let after = sprintf "%s-2" Category
            let! _ = Register before "Linus"
            // In the category stream before the group is created from its end
            do! Eventually (TimeSpan.FromSeconds 30.0) "the first parcel is in the category stream" (fun () -> Linked 1)
            use cancellation = new CancellationTokenSource()
            let! running = Start cancellation.Token

            let! eventId = Register after "Linus"

            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy reacts to the second parcel" (fun () ->
                    task { return not (List.isEmpty (HandledFor after)) })
            // One event at a time, in order: the first would have come before it
            Assert.Empty(HandledFor before)
            let event, origin = List.exactlyOne (HandledFor after)
            Assert.Equal(ParcelEvents.Registered { Id = after; Recipient = "Linus" }, event)
            Assert.Equal(
                { Policy = "Recorded"; Handler = "RecordingParcelHandler"; EventType = "ParcelRegistered"; EventId = eventId; Stream = after; Position = 0UL },
                origin)
            cancellation.Cancel()
            do! running
        }

    [<Fact>]
    member this.``An event whose handler keeps failing is retried, then parked, and the policy reacts to the next``() =
        task {
            let failing = sprintf "%s-1" Category
            let next = sprintf "%s-2" Category
            Reactions.FailFor.[failing] <- true
            use cancellation = new CancellationTokenSource()
            let! running = Start cancellation.Token

            let! _ = Register failing "Linus"
            let! _ = Register next "Linus"

            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy reacts to the next parcel" (fun () ->
                    task { return not (List.isEmpty (HandledFor next)) })
            // The first attempt and the 2 retries
            Assert.Equal(3, Reactions.Attempts |> Seq.filter (fun origin -> origin.Stream = failing) |> Seq.length)
            Assert.Empty(HandledFor failing)
            Assert.Equal(1L, (Statuses.Of("Recorded", Stream, "Recorded")).Parked)
            do! Eventually (TimeSpan.FromSeconds 30.0) "KurrentDB holds the parked event" (fun () ->
                    task {
                        let! info = Subscriptions.GetInfoToStreamAsync(Stream, "Recorded")
                        return info.Stats.ParkedMessageCount = 1L
                    })
            cancellation.Cancel()
            do! running
        }

    [<Fact>]
    member this.``Parked events replayed once their cause is fixed are handled, and leave the parked events``() =
        task {
            let first = sprintf "%s-1" Category
            let second = sprintf "%s-2" Category
            do! Park [ first; second ]

            Reactions.FailFor.Clear()
            let! replay = Replay CancellationToken.None

            Assert.Equal(Some { Replayed = 2L; ParkedAgain = 0L }, replay)
            Assert.Equal(1, List.length (HandledFor first))
            Assert.Equal(1, List.length (HandledFor second))
            let! parked = ParkedStreams ()
            Assert.Empty(parked)
            let! count = Subscription().ParkedCountAsync(CancellationToken.None)
            Assert.Equal(0L, count)
        }

    [<Fact>]
    member this.``A replayed event that still fails is parked anew, and the others leave the parked events``() =
        task {
            let fixedOne = sprintf "%s-1" Category
            let stillFailing = sprintf "%s-2" Category
            do! Park [ fixedOne; stillFailing ]

            Reactions.FailFor.TryRemove fixedOne |> ignore
            let! replay = Replay CancellationToken.None

            Assert.Equal(Some { Replayed = 2L; ParkedAgain = 1L }, replay)
            Assert.Equal(1, List.length (HandledFor fixedOne))
            Assert.Empty(HandledFor stillFailing)
            let! parked = ParkedStreams ()
            Assert.Equal<string list>([ stillFailing ], parked)
            let! count = Subscription().ParkedCountAsync(CancellationToken.None)
            Assert.Equal(1L, count)

            // Fixed too: the next replay handles it
            Reactions.FailFor.Clear()
            let! again = Replay CancellationToken.None
            Assert.Equal(Some { Replayed = 1L; ParkedAgain = 0L }, again)
            Assert.Equal(1, List.length (HandledFor stillFailing))
        }

    [<Fact>]
    member this.``A replay stopped on an event leaves it and the ones after it parked``() =
        task {
            let first = sprintf "%s-1" Category
            let second = sprintf "%s-2" Category
            do! Park [ first; second ]
            Reactions.FailFor.Clear()
            let attemptsBefore = Reactions.Attempts.Count
            Reactions.Release <- TaskCompletionSource()

            // The application stops while the replay's handler works on the first: it isn't handled
            use stopping = new CancellationTokenSource()
            let replaying = Replay stopping.Token
            do! Eventually (TimeSpan.FromSeconds 30.0) "the handler has the first parked event" (fun () ->
                    task { return Reactions.Attempts.Count > attemptsBefore })
            stopping.Cancel()
            Reactions.Release.SetException(OperationCanceledException "stopping")
            let! stopped = Record.ExceptionAsync(fun () -> replaying :> Task)
            Assert.IsAssignableFrom<OperationCanceledException>(stopped) |> ignore

            Assert.Empty(HandledFor first)
            let! parked = ParkedStreams ()
            Assert.Equal<string list>([ first; second ], parked)
            let! count = Subscription().ParkedCountAsync(CancellationToken.None)
            Assert.Equal(2L, count)

            // The next start replays both
            Reactions.Release <- null
            let! replay = Replay CancellationToken.None
            Assert.Equal(Some { Replayed = 2L; ParkedAgain = 0L }, replay)
            Assert.Equal(1, List.length (HandledFor first))
            Assert.Equal(1, List.length (HandledFor second))
        }

    [<Fact>]
    member this.``A host that replays its parked events on start handles the one its previous run parked``() =
        task {
            let id = "ReplayedParcels-1"
            let CreateHost () =
                let builder = Host.CreateApplicationBuilder(HostApplicationBuilderSettings(DisableDefaults = true))
                builder.Configuration.AddConfiguration(databases.Configuration "Rosetta-PolicyTests") |> ignore
                builder.Services.AddSingleton<ParcelReactions>(Reactions).AddSingleton<PolicyRetries>(Retries) |> ignore
                builder.UsePolicies<SI.Rosetta.Policies.HostBuilder.KurrentDB>(fun policies ->
                    policies.Policy<ReplayedParcelPolicy>()) |> ignore
                builder.Build()
            let Subscribed (host: IHost) =
                let statuses = host.Services.GetRequiredService<PolicyStatuses>()
                Eventually (TimeSpan.FromSeconds 30.0) "the policy is subscribed" (fun () ->
                    task { return statuses.TryFind "ReplayedParcel" |> Option.exists (fun status -> status.State = PolicyState.Running) })
            // The first run: its handler fails on the event every time, so it's parked
            Reactions.FailFor.[id] <- true
            use first = CreateHost ()
            do! first.StartAsync()
            do! Subscribed first
            let! eventId = Register id "Linus"
            do! Eventually (TimeSpan.FromSeconds 30.0) "KurrentDB holds the parked event" (fun () ->
                    task {
                        let! info = Subscriptions.GetInfoToStreamAsync("$ce-ReplayedParcels", "ReplayedParcel")
                        return info.Stats.ParkedMessageCount = 1L
                    })
            let ParkedNow (host: IHost) =
                host.Services.GetRequiredService<PolicyStatuses>().TryFind "ReplayedParcel" |> Option.map (fun status -> status.ParkedNow)
            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy counts the parked event" (fun () ->
                    task { return ParkedNow first = Some 1L })
            do! first.StopAsync()
            Assert.Empty(HandledFor id)

            // The fix is deployed: the next run replays it as it starts
            Reactions.FailFor.TryRemove id |> ignore
            use second = CreateHost ()
            do! second.StartAsync()

            do! Eventually (TimeSpan.FromSeconds 30.0) "the parked event is handled" (fun () ->
                    task { return not (List.isEmpty (HandledFor id)) })
            Assert.Equal(eventId, (snd (List.exactlyOne (HandledFor id))).EventId)
            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy counts nothing parked" (fun () ->
                    task { return ParkedNow second = Some 0L })
            do! second.StopAsync()
        }

    [<Fact>]
    member this.``An event the policy stopped on before acknowledging it comes again when it starts again``() =
        task {
            let id = sprintf "%s-1" Category
            Reactions.Release <- TaskCompletionSource()
            let first = new CancellationTokenSource()
            let! running = Start first.Token

            let! eventId = Register id "Linus"
            do! Eventually (TimeSpan.FromSeconds 30.0) "the handler has the event" (fun () ->
                    task { return not Reactions.Attempts.IsEmpty })
            // The application stops while the handler works: the event isn't acknowledged
            first.Cancel()
            Reactions.Release.SetException(OperationCanceledException "stopping")
            do! running
            first.Dispose()
            Assert.Empty(HandledFor id)

            Reactions.Release <- null
            use second = new CancellationTokenSource()
            let! runningAgain = Start second.Token

            do! Eventually (TimeSpan.FromSeconds 30.0) "the event comes again" (fun () ->
                    task { return not (List.isEmpty (HandledFor id)) })
            Assert.Equal(eventId, (snd (List.exactlyOne (HandledFor id))).EventId)
            second.Cancel()
            do! runningAgain
        }

    [<Fact>]
    member this.``UsePolicies runs a policy whose handler runs a command on an Aggregate, in the command's trace``() =
        task {
            use listener = new RosettaListener()
            let builder = Host.CreateApplicationBuilder(HostApplicationBuilderSettings(DisableDefaults = true))
            builder.Configuration.AddConfiguration(databases.Configuration "Rosetta-PolicyTests") |> ignore
            builder.UseAggregatesWithEventSourcing<SI.Rosetta.Aggregates.HostBuilder.KurrentDB>(fun aggregates ->
                aggregates.Handler<ParcelAggregateHandler>()) |> ignore
            builder.UsePolicies<SI.Rosetta.Policies.HostBuilder.KurrentDB>(fun policies ->
                policies.Policy<ForwardingPolicy>()) |> ignore
            use host = builder.Build()
            do! host.StartAsync()
            let statuses = host.Services.GetRequiredService<PolicyStatuses>()
            do! Eventually (TimeSpan.FromSeconds 30.0) "the policy is subscribed" (fun () ->
                    task { return statuses.TryFind "Forwarding" |> Option.exists (fun status -> status.State = PolicyState.Running) })

            let id = sprintf "Parcels-%s" (Guid.NewGuid().ToString("N"))
            let request = (new Activity("Register a parcel")).Start()
            do! host.Services.GetRequiredService<IParcelAggregateHandler>().ExecuteAsync(ParcelCommands.Register { Id = id; Recipient = "Linus" })
            request.Stop()

            let repository = host.Services.GetRequiredService<IEventSourcedAggregateRepository>()
            do! Eventually (TimeSpan.FromSeconds 30.0) "the parcel is forwarded to Margaret" (fun () ->
                    task {
                        let! parcel = repository.GetAsync<ParcelAggregateState>(id)
                        return parcel |> Option.exists (fun parcel -> parcel.Recipient = "Margaret")
                    })
            let InTrace () = listener.Activities |> Array.filter (fun activity -> activity.TraceId = request.TraceId)
            do! Eventually (TimeSpan.FromSeconds 10.0) "the readdressing is in the registration's trace" (fun () ->
                    task { return InTrace () |> Array.exists (fun activity -> activity.DisplayName = "Parcel ReaddressParcel") })
            let registered = InTrace () |> Array.find (fun activity -> activity.DisplayName = "Parcel RegisterParcel")
            let reacted = InTrace () |> Array.find (fun activity -> activity.DisplayName = "Forwarding ParcelRegistered")
            let readdressed = InTrace () |> Array.find (fun activity -> activity.DisplayName = "Parcel ReaddressParcel")
            Assert.Equal(registered.SpanId, reacted.ParentSpanId)
            Assert.Equal(reacted.SpanId, readdressed.ParentSpanId)
            Assert.Equal(box "handled", reacted.GetTagItem "rosetta.outcome")
            do! host.StopAsync()
        }
