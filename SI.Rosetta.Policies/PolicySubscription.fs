namespace SI.Rosetta.Policies

open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open SI.Rosetta.Common

/// An event as the subscription read it for the policy
[<RequireQualifiedAccess>]
type PolicyEventRead<'TEvents when 'TEvents :> IAggregateEvents> =
    /// A case of the policy's events DU, through the upcasters
    | Event of 'TEvents
    /// A record type the DU has no case for
    | Unknown
    /// Its data doesn't fit its record, or an upcaster threw: reading it again would fail the same way
    | Unreadable of error: exn

/// An event the subscription delivered
type PolicyDelivery<'TEvents when 'TEvents :> IAggregateEvents> =
    { Read: PolicyEventRead<'TEvents>
      /// The event's origin; the runner hands each handler its own, with its Handler
      Origin: PolicyOrigin
      /// The trace the event was stored in, which the policy's span continues
      Trace: ActivityContext }

/// What became of an event, and so what the subscription tells the store: acknowledged, or parked
[<RequireQualifiedAccess>]
type PolicyOutcome =
    /// Every handler returned: acknowledged
    | Handled
    /// The policy has no case for it: acknowledged
    | Skipped
    /// It failed every attempt, or can't be read: parked, so it can be replayed once fixed
    | Parked of error: exn

/// A policy's connection to its stream (infrastructure: SI.Rosetta.Policies.KurrentDB implements it)
type IPolicySubscription<'TEvents when 'TEvents :> IAggregateEvents> =
    /// Subscribes (creating what the store needs, the first time), calls subscribed once the store confirms it, then hands
    /// each event to handle, one at a time, and settles it as handle answers. Completes when cancellationToken is
    /// canceled, or when there's nothing more to deliver; throws when the subscription drops. An event that handle
    /// didn't answer (the application stopped) is left unsettled, so the store delivers it again
    abstract member RunAsync:
        handle: (PolicyDelivery<'TEvents> -> Task<PolicyOutcome>) * subscribed: (unit -> unit) * cancellationToken: CancellationToken -> Task

    /// Asks the store to deliver the events it parked for the policy again, after the ones it's on. Answers how many
    /// were parked, or None when there's nothing to replay from yet (the policy has never subscribed)
    abstract member ReplayParkedAsync: cancellationToken: CancellationToken -> Task<int64 option>

/// Creates each policy's subscription (infrastructure)
type IPolicySubscriptionFactory =
    abstract member Create<'TEvents when 'TEvents :> IAggregateEvents> : policy: PolicyInfo -> IPolicySubscription<'TEvents>
