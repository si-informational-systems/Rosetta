namespace SI.Rosetta.Policies

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics.Metrics
open SI.Rosetta.Common

/// How a policy's subscription is doing. A failing event doesn't change it: it's retried, then parked
[<RequireQualifiedAccess>]
type PolicyState =
    /// Not subscribed yet
    | Starting
    /// Subscribed: reacting to its events
    | Running
    /// Its subscription dropped, and it's subscribing again, without having dropped FailuresBeforeFaulted times in a row
    | Retrying
    /// Dropped FailuresBeforeFaulted times in a row without subscribing in between: still retrying, every MaxDelay
    | Faulted

/// One policy's status, as its runner reports it
[<Sealed; AllowNullLiteral>]
type PolicyStatus internal (name: string, stream: string, group: string, changed: PolicyStatus -> unit) as this =
    let Lock = obj()
    let mutable CurrentState = PolicyState.Starting
    let mutable Failures = 0
    let mutable LastFailure: string = null
    let mutable ParkedEvents = 0L
    let mutable ParkedInStore = 0L
    let mutable ChangedAt = DateTimeOffset.UtcNow

    /// Runs update under the lock, then tells the registry when the state changed
    let Update (update: unit -> 'T) =
        let before, result, after =
            lock Lock (fun () ->
                let before = CurrentState
                let result = update ()
                if CurrentState <> before then ChangedAt <- DateTimeOffset.UtcNow
                before, result, CurrentState)
        if after <> before then changed this
        result

    member this.Name = name
    member this.Stream = stream
    member this.Group = group
    member this.State = lock Lock (fun () -> CurrentState)
    /// Drops in a row since it last subscribed
    member this.ConsecutiveFailures = lock Lock (fun () -> Failures)
    /// The last drop's message, or null
    member this.LastError = lock Lock (fun () -> LastFailure)
    /// The events it parked since the application started
    member this.Parked = lock Lock (fun () -> ParkedEvents)
    /// The events parked for it in the store now, by any instance, as it last counted them: after a replay, and every
    /// PolicyRetries.ParkedCountInterval
    member this.ParkedNow = lock Lock (fun () -> ParkedInStore)
    /// When it went into its State
    member this.Since = lock Lock (fun () -> ChangedAt)

    /// Subscribed: Running, with no failures in a row. Answers the state it was in before
    member this.Subscribed() =
        Update (fun () ->
            let before = CurrentState
            Failures <- 0
            CurrentState <- PolicyState.Running
            before)

    /// Drop number failures in a row: Faulted from faultedFrom on, Retrying before. Answers the new state
    member this.Failed(failures: int, error: string, faultedFrom: int) =
        Update (fun () ->
            Failures <- failures
            LastFailure <- error
            CurrentState <- if failures >= faultedFrom then PolicyState.Faulted else PolicyState.Retrying
            CurrentState)

    /// An event parked
    member this.EventParked() =
        lock Lock (fun () -> ParkedEvents <- ParkedEvents + 1L)

    /// The events parked for it in the store, counted
    member this.Counted(parked: int64) =
        lock Lock (fun () -> ParkedInStore <- parked)

/// Every policy's status in this service, by name: what the "rosetta-policies" health check and the
/// rosetta.policies.unhealthy gauge report
[<Sealed>]
type PolicyStatuses() as this =
    // Every PolicyStatuses of the process, for the gauge: weakly, so a disposed host's are let go
    static let Live = List<WeakReference<PolicyStatuses>>()

    static let Alive () =
        lock Live (fun () ->
            Live.RemoveAll(fun reference -> not (fst (reference.TryGetTarget()))) |> ignore
            Live |> Seq.choose (fun reference -> match reference.TryGetTarget() with | true, statuses -> Some statuses | _ -> None) |> Seq.toArray)

    static let Measure () : IEnumerable<Measurement<int>> =
        [| for statuses in Alive () do
               for status in statuses.All do
                   let state = status.State
                   yield Measurement<int>(
                       (if state = PolicyState.Faulted then 1 else 0),
                       KeyValuePair("rosetta.policy", box status.Name),
                       KeyValuePair("rosetta.state", box ((string state).ToLowerInvariant()))) |]
        :> IEnumerable<_>

    /// 1 for each policy that's Faulted, 0 for the others, by policy and state: alert on its sum > 0
    static let Unhealthy =
        RosettaTelemetry.Meter.CreateObservableGauge<int>(
            "rosetta.policies.unhealthy", Func<IEnumerable<Measurement<int>>>(Measure), "{policy}",
            "Policies that are faulted (1), and the others (0)")

    static let MeasureParked () : IEnumerable<Measurement<int64>> =
        [| for statuses in Alive () do
               for status in statuses.All do
                   yield Measurement<int64>(status.ParkedNow, KeyValuePair("rosetta.policy", box status.Name)) |]
        :> IEnumerable<_>

    /// The events parked for each policy in the store now, by any instance, until they're replayed: alert on it > 0.
    /// Counted from the parked stream, not taken from KurrentDB's statistics: KurrentDB counts in memory what it parks
    /// and removes itself, so it doesn't see Rosetta's replay take them out
    static let ParkedEvents =
        RosettaTelemetry.Meter.CreateObservableGauge<int64>(
            "rosetta.policy.parked_events", Func<IEnumerable<Measurement<int64>>>(MeasureParked), "{event}",
            "Events parked for the policy in the store now, until they're replayed")

    let Statuses = ConcurrentDictionary<string, PolicyStatus>(StringComparer.Ordinal)
    let StateChangedEvent = Event<PolicyStatus>()

    do
        Unhealthy |> ignore
        ParkedEvents |> ignore
        lock Live (fun () -> Live.Add(WeakReference<PolicyStatuses>(this)))

    /// The policy's status, added (Starting) the first time
    member this.Of(name: string, stream: string, group: string) =
        Statuses.GetOrAdd(name, fun name -> PolicyStatus(name, stream, group, StateChangedEvent.Trigger))

    member this.TryFind(name: string) =
        match Statuses.TryGetValue name with
        | true, status -> Some status
        | false, _ -> None

    /// Every policy's status, by name
    member this.All : IReadOnlyList<PolicyStatus> =
        Statuses.Values |> Seq.sortBy (fun status -> status.Name) |> Seq.toArray :> IReadOnlyList<_>

    /// A policy went into another state
    [<CLIEvent>]
    member this.StateChanged = StateChangedEvent.Publish
