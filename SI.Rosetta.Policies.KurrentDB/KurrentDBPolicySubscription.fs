namespace SI.Rosetta.Policies.KurrentDB

open System
open System.Collections.Generic
open System.Diagnostics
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
/// streams. Each consumer holds one event at a time: KurrentDB sends the next once it's acknowledged or parked
type KurrentDBPolicySubscription<'TEvents when 'TEvents :> IAggregateEvents>
    (client: KurrentDBClient, subscriptions: KurrentDBPersistentSubscriptionsClient, upcasters: IEventUpcaster seq,
     policy: PolicyInfo, logger: ILogger) =
    let Upcasters = Seq.toArray upcasters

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

    member private this.DeliverAsync(subscription: KurrentDBPersistentSubscriptionsClient.PersistentSubscriptionResult,
                                     resolved: ResolvedEvent, handle: PolicyDelivery<'TEvents> -> Task<PolicyOutcome>) =
        task {
            // A link to an event that was deleted: there's nothing to react to
            if isNull (box resolved.Event) then
                do! subscription.Ack([| resolved |]).ConfigureAwait(false)
            else
                let stored = resolved.Event
                let delivery =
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
                // Settled as resolved, so by its link's id on a $ce- or cp- stream: the one the group knows it by
                match! (handle delivery).ConfigureAwait(false) with
                | PolicyOutcome.Parked error ->
                    do! subscription.Nack(PersistentSubscriptionNakEventAction.Park, sprintf "%s: %s" (error.GetType().Name) error.Message, [| resolved |]).ConfigureAwait(false)
                | PolicyOutcome.Handled
                | PolicyOutcome.Skipped -> do! subscription.Ack([| resolved |]).ConfigureAwait(false)
        }

    interface IPolicySubscription<'TEvents> with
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

        /// The group's parked events, moved back by KurrentDB to be delivered after the ones it holds. Their count is
        /// read first, for the log: the group's statistics hold it
        member this.ReplayParkedAsync(cancellationToken) =
            task {
                let! info =
                    task {
                        try
                            let! info = subscriptions.GetInfoToStreamAsync(policy.Stream, policy.Group, cancellationToken = cancellationToken).ConfigureAwait(false)
                            return Some info
                        with :? PersistentSubscriptionNotFoundException -> return None
                    }
                match info with
                | None -> return None
                | Some info ->
                    do! subscriptions.ReplayParkedMessagesToStreamAsync(policy.Stream, policy.Group, cancellationToken = cancellationToken).ConfigureAwait(false)
                    return Some info.Stats.ParkedMessageCount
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
