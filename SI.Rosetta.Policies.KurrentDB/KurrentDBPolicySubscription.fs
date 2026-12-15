namespace SI.Rosetta.Policies.KurrentDB

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open FSharp.Control
open Grpc.Core
open KurrentDB.Client
open Microsoft.Extensions.Logging
open SI.Rosetta.Common
open SI.Rosetta.Policies
open SI.Rosetta.Serialization

/// A policy's KurrentDB persistent subscription group: KurrentDB keeps its position, so Rosetta writes no checkpoint, and
/// an event that isn't acknowledged (the application stopped or crashed on it) is delivered again. Rosetta creates the
/// group the first time, from the stream's end, resolving the links of category ($ce-) and custom projection (cp-)
/// streams. Each consumer holds one event at a time: KurrentDB sends the next once it's acknowledged or parked. Rosetta
/// replays the parked events itself, from the group's parked stream: reading it, appending to it and moving its start
/// takes a user allowed to read and write it when access control is on (an admin, by default)
type KurrentDBPolicySubscription<'TEvents when 'TEvents :> IAggregateEvents>
    (client: KurrentDBClient, subscriptions: KurrentDBPersistentSubscriptionsClient, upcasters: IEventUpcaster seq,
     policy: PolicyInfo, logger: ILogger) =
    let Upcasters = Seq.toArray upcasters
    /// KurrentDB's stream of the group's parked events: links to them
    let ParkedStream = sprintf "$persistentsubscription-%s::%s-parked" policy.Stream policy.Group
    let LinkTo = "$>"

    /// The position after the stream's last event, or its start when it has none yet
    member private this.EndOfStreamAsync(cancellationToken: CancellationToken) =
        task {
            let read = client.ReadStreamAsync(Direction.Backwards, policy.Stream, StreamPosition.End, 1L, resolveLinkTos = false, cancellationToken = cancellationToken)
            match! read.ReadState.ConfigureAwait(false) with
            | ReadState.StreamNotFound -> return StreamPosition.Start
            | _ ->
                match! (read |> TaskSeq.tryHead).ConfigureAwait(false) with
                | Some last -> return StreamPosition(last.OriginalEventNumber.ToUInt64() + 1UL)
                | None -> return StreamPosition.Start
        }

    /// Creates the group when it's missing. It starts after the event that's last now, a position fixed in the group:
    /// a group told to start from the stream's "end" looks for the end again each time it starts without a checkpoint
    /// (KurrentDB restarted before writing the first one), and would miss the events stored meanwhile
    member private this.EnsureGroupAsync(cancellationToken: CancellationToken) =
        task {
            let! startFrom = this.EndOfStreamAsync(cancellationToken).ConfigureAwait(false)
            // A checkpoint after every event it can: after a KurrentDB restart, as few events as possible come again
            let settings = PersistentSubscriptionSettings(resolveLinkTos = true, startFrom = startFrom, checkPointLowerBound = 1)
            try
                do! subscriptions.CreateToStreamAsync(policy.Stream, policy.Group, settings, cancellationToken = cancellationToken).ConfigureAwait(false)
                logger.LogInformation("Policy {Name} CREATED its persistent subscription group {Group} on {Stream}, from event {StartFrom}: it reacts to the events stored from now on.",
                    policy.Name, policy.Group, policy.Stream, startFrom.ToUInt64())
            with :? RpcException as rpc when rpc.StatusCode = StatusCode.AlreadyExists -> ()
        }

    member private this.Read(resolved: ResolvedEvent) =
        try
            match KurrentDBSerialization.TryDeserializeWith<'TEvents> Upcasters resolved with
            | Some event -> PolicyEventRead.Event event
            | None -> PolicyEventRead.Unknown
        with ex -> PolicyEventRead.Unreadable ex

    /// The event a link resolved to (on a $ce- or cp- stream, or in the parked stream), as the handlers are handed it
    member private this.DeliveryOf(resolved: ResolvedEvent) : PolicyDelivery<'TEvents> =
        let stored = resolved.Event
        { Read = this.Read resolved
          Origin =
            { Policy = policy.Name
              Handler = String.Empty
              EventType = stored.EventType
              EventId = stored.EventId.ToGuid()
              Stream = stored.EventStreamId
              Position = stored.EventNumber.ToUInt64() }
          // Read only when someone listens
          Trace =
            if RosettaTelemetry.ActivitySource.HasListeners() then KurrentDBSerialization.TraceContextOf resolved
            else ActivityContext() }

    member private this.DeliverAsync(subscription: KurrentDBPersistentSubscriptionsClient.PersistentSubscriptionResult,
                                     resolved: ResolvedEvent, handle: PolicyDelivery<'TEvents> -> Task<PolicyOutcome>) =
        task {
            // A link to an event that was deleted: there's nothing to react to
            if isNull (box resolved.Event) then
                do! subscription.Ack([| resolved |]).ConfigureAwait(false)
            else
                // Settled as resolved, so by its link's id on a $ce- or cp- stream: the one the group knows it by
                match! (handle (this.DeliveryOf resolved)).ConfigureAwait(false) with
                | PolicyOutcome.Parked error ->
                    do! subscription.Nack(PersistentSubscriptionNakEventAction.Park, sprintf "%s: %s" (error.GetType().Name) error.Message, [| resolved |]).ConfigureAwait(false)
                | PolicyOutcome.Handled
                | PolicyOutcome.Skipped -> do! subscription.Ack([| resolved |]).ConfigureAwait(false)
        }

    /// How many events the group's parked stream holds, and the last one's number; None when it holds none
    member private this.ParkedAsync(cancellationToken: CancellationToken) : Task<(int64 * uint64) option> =
        task {
            let read = client.ReadStreamAsync(Direction.Backwards, ParkedStream, StreamPosition.End, 1L, resolveLinkTos = false, cancellationToken = cancellationToken)
            match! read.ReadState.ConfigureAwait(false) with
            | ReadState.StreamNotFound -> return None
            | _ ->
                match! (read |> TaskSeq.tryHead).ConfigureAwait(false) with
                | None -> return None
                | Some newest ->
                    let last = newest.OriginalEventNumber.ToUInt64()
                    let! metadata = client.GetStreamMetadataAsync(ParkedStream, cancellationToken = cancellationToken).ConfigureAwait(false)
                    let first = if metadata.Metadata.TruncateBefore.HasValue then metadata.Metadata.TruncateBefore.Value.ToUInt64() else 0UL
                    return if last < first then None else Some (int64 (last - first + 1UL), last)
        }

    /// Parks the event anew, as KurrentDB parks one: a link to it, keeping where it was in the group's stream (the parked
    /// link's metadata), with when and why
    member private this.ParkAgainAsync(parked: ResolvedEvent, error: exn, cancellationToken: CancellationToken) =
        task {
            let metadata =
                if isNull (box parked.Link) then JsonObject()
                else
                    try
                        match JsonNode.Parse(Encoding.UTF8.GetString(parked.Link.Metadata.Span)) with
                        | :? JsonObject as kept -> kept
                        | _ -> JsonObject()
                    with _ -> JsonObject()
            metadata.["added"] <- JsonValue.Create(DateTimeOffset.UtcNow)
            metadata.["reason"] <- JsonValue.Create(sprintf "Parked again by Rosetta's replay. %s: %s" (error.GetType().Name) error.Message)
            let target = Encoding.UTF8.GetBytes(sprintf "%d@%s" (parked.Event.EventNumber.ToUInt64()) parked.Event.EventStreamId)
            let link =
                EventData(Uuid.NewUuid(), LinkTo, ReadOnlyMemory(target), Nullable(ReadOnlyMemory(Encoding.UTF8.GetBytes(metadata.ToJsonString()))),
                          "application/octet-stream")
            let! _ = client.AppendToStreamAsync(ParkedStream, StreamState.Any, [ link ], cancellationToken = cancellationToken).ConfigureAwait(false)
            ()
        }

    /// Takes the parked events before position out, as KurrentDB's own replay does: the parked stream's start moves past
    /// them. The rest of its metadata is kept
    member private this.TruncateParkedBeforeAsync(before: uint64, cancellationToken: CancellationToken) =
        task {
            let mutable attempt = 0
            let mutable written = false
            while not written do
                attempt <- attempt + 1
                let! current = client.GetStreamMetadataAsync(ParkedStream, cancellationToken = cancellationToken).ConfigureAwait(false)
                let kept = current.Metadata
                if kept.TruncateBefore.HasValue && kept.TruncateBefore.Value.ToUInt64() >= before then written <- true
                else
                    let expected =
                        if current.MetastreamRevision.HasValue then StreamState.StreamRevision(current.MetastreamRevision.Value.ToUInt64())
                        else StreamState.NoStream
                    let updated = StreamMetadata(kept.MaxCount, kept.MaxAge, Nullable(StreamPosition before), kept.CacheControl, kept.Acl, kept.CustomMetadata)
                    try
                        let! _ = client.SetStreamMetadataAsync(ParkedStream, expected, updated, cancellationToken = cancellationToken).ConfigureAwait(false)
                        written <- true
                    // Another instance moved it meanwhile: read it again
                    with :? WrongExpectedVersionException when attempt < 5 -> ()
        }

    interface IPolicySubscription<'TEvents> with
        member this.ParkedCountAsync(cancellationToken) =
            task {
                match! this.ParkedAsync(cancellationToken).ConfigureAwait(false) with
                | Some (count, _) -> return count
                | None -> return 0L
            }

        member this.RunAsync(handle, subscribed, cancellationToken) =
            task {
                do! this.EnsureGroupAsync(cancellationToken).ConfigureAwait(false)
                use subscription = subscriptions.SubscribeToStream(policy.Stream, policy.Group, bufferSize = 1, cancellationToken = cancellationToken)
                let delivering =
                    subscription.Messages
                    |> TaskSeq.iterAsync (fun message ->
                        task {
                            match message with
                            | :? PersistentSubscriptionMessage.SubscriptionConfirmation -> subscribed ()
                            | :? PersistentSubscriptionMessage.Event as delivered -> do! this.DeliverAsync(subscription, delivered.ResolvedEvent, handle).ConfigureAwait(false)
                            // Deleted since it was created: the next attempt creates it again
                            | :? PersistentSubscriptionMessage.NotFound -> raise (PersistentSubscriptionNotFoundException(policy.Stream, policy.Group))
                            | _ -> ()
                        })
                do! delivering.ConfigureAwait(false)
                // KurrentDB ended the subscription: subscribing again goes on where it stopped
                if not cancellationToken.IsCancellationRequested then
                    raise (PersistentSubscriptionDroppedByServerException(policy.Stream, policy.Group))
            } :> Task

        /// Not KurrentDB's own replay, which empties the parked stream as it starts and holds the events in memory until
        /// they're acknowledged: a KurrentDB restart in between loses them. Rosetta reads the parked stream itself and
        /// moves its start past each event only once it's handled, or parked anew. KurrentDB's statistics don't see it:
        /// they count in memory what KurrentDB parks and removes itself (ParkedCountAsync counts the stream)
        member this.ReplayParkedAsync(handle, cancellationToken) =
            task {
                let! created =
                    task {
                        try
                            let! _ = subscriptions.GetInfoToStreamAsync(policy.Stream, policy.Group, cancellationToken = cancellationToken).ConfigureAwait(false)
                            return true
                        with :? PersistentSubscriptionNotFoundException -> return false
                    }
                if not created then return None
                else
                    let! parked = this.ParkedAsync(cancellationToken).ConfigureAwait(false)
                    let mutable replayed = 0L
                    let mutable parkedAgain = 0L
                    match parked with
                    | None -> ()
                    | Some (_, last) ->
                        // Up to the last one parked now: the ones parked anew come after it
                        let read = client.ReadStreamAsync(Direction.Forwards, ParkedStream, StreamPosition.Start, resolveLinkTos = true, cancellationToken = cancellationToken)
                        use events = read.GetAsyncEnumerator(cancellationToken)
                        let mutable reading = true
                        while reading do
                            let! more = events.MoveNextAsync().ConfigureAwait(false)
                            if not more || events.Current.OriginalEventNumber.ToUInt64() > last then reading <- false
                            else
                                let link = events.Current
                                // A link to an event that was deleted: there's nothing to react to
                                if not (isNull (box link.Event)) then
                                    match! (handle (this.DeliveryOf link)).ConfigureAwait(false) with
                                    | PolicyOutcome.Parked error ->
                                        do! this.ParkAgainAsync(link, error, cancellationToken).ConfigureAwait(false)
                                        parkedAgain <- parkedAgain + 1L
                                    | PolicyOutcome.Handled
                                    | PolicyOutcome.Skipped -> ()
                                    replayed <- replayed + 1L
                                do! this.TruncateParkedBeforeAsync(link.OriginalEventNumber.ToUInt64() + 1UL, cancellationToken).ConfigureAwait(false)
                    return Some { Replayed = replayed; ParkedAgain = parkedAgain }
            }

/// Every policy's subscription shares the application's clients (see KurrentDBServices.AddKurrentDBClients)
type KurrentDBPolicySubscriptionFactory
    (loggerFactory: ILoggerFactory, client: KurrentDBClient, subscriptions: KurrentDBPersistentSubscriptionsClient,
     upcasters: IEnumerable<IEventUpcaster>) =

    interface IPolicySubscriptionFactory with
        member this.Create<'TEvents when 'TEvents :> IAggregateEvents>(policy: PolicyInfo) =
            KurrentDBPolicySubscription<'TEvents>(
                client, subscriptions, upcasters, policy, loggerFactory.CreateLogger<KurrentDBPolicySubscription<'TEvents>>())
            :> IPolicySubscription<'TEvents>
