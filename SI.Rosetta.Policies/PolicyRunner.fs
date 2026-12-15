namespace SI.Rosetta.Policies

open System
open System.Collections.Generic
open System.Diagnostics
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open SI.Rosetta.Common

/// A policy and its subscription, as the hosted service runs them
type IPolicyRunner =
    abstract member Policy: PolicyInfo
    /// Runs until cancellationToken is canceled, subscribing again whenever the subscription drops
    abstract member RunAsync: cancellationToken: CancellationToken -> Task

/// A handler that threw on an event
type internal HandlerFailure = { Handler: Type; Error: exn }

/// Runs a policy over its subscription: one event at a time, in the order the subscription delivers them. Each event goes
/// to the policy's handlers, one at a time in the order it declares them, each resolved for it; once they've all
/// returned, it's acknowledged. When one throws, the event is handled again by every handler, from the first, after a
/// growing delay (PolicyRetries), and parked once the retries run out, so the next event isn't held up. A dropped
/// subscription subscribes again, waiting longer each time, and the policy's status says Retrying, then Faulted
type PolicyRunner<'TEvents when 'TEvents :> IAggregateEvents>
    (policy: PolicyInfo, handlerTypes: Type[], services: IServiceProvider, subscription: IPolicySubscription<'TEvents>,
     retries: PolicyRetries, statuses: PolicyStatuses, logger: ILogger) =

    let CurrentStatus = statuses.Of(policy.Name, policy.Stream, policy.Group)
    let PolicyTag = PolicyTelemetry.PolicyTag policy.Name
    // Each skipped event type is logged as a warning the first time only
    let SkippedEventTypes = HashSet<string>()
    let mutable Failures = 0

    member this.Policy = policy

    /// The policy's status
    member this.Status = CurrentStatus

    /// One attempt, in a DI scope of its own: the handlers and their services created for it alone, so a retry doesn't
    /// reuse what the failure may have left broken. The first handler that throws stops it
    member private this.HandleOnceAsync(event: 'TEvents, origin: PolicyOrigin) : Task<Result<unit, HandlerFailure>> =
        task {
            let scope = services.CreateAsyncScope()
            let! result =
                task {
                    let mutable failure = None
                    let mutable index = 0
                    while failure.IsNone && index < handlerTypes.Length do
                        let handlerType = handlerTypes.[index]
                        try
                            let handler = scope.ServiceProvider.GetRequiredService(handlerType) :?> IPolicyHandler<'TEvents>
                            // A handler that throws before returning its Task fails like one whose Task faults
                            do! handler.Handle(event, { origin with Handler = handlerType.Name }).ConfigureAwait(false)
                        with ex ->
                            failure <- Some { Handler = handlerType; Error = ex }
                        index <- index + 1
                    return match failure with Some failure -> Error failure | None -> Ok ()
                }
            do! scope.DisposeAsync().ConfigureAwait(false)
            return result
        }

    member private this.HandleWithRetriesAsync(event: 'TEvents, origin: PolicyOrigin, activity: Activity, cancellationToken: CancellationToken) =
        task {
            let mutable attempt = 1
            let mutable outcome = None
            while outcome.IsNone do
                match! this.HandleOnceAsync(event, origin).ConfigureAwait(false) with
                | Ok () -> outcome <- Some PolicyOutcome.Handled
                // The application is stopping: the event stays unacknowledged, and comes again
                | Error failure when cancellationToken.IsCancellationRequested ->
                    raise (OperationCanceledException("The application stopped while the policy handled an event.", failure.Error, cancellationToken))
                | Error failure when attempt <= retries.Retries ->
                    let delay = retries.Delay attempt
                    logger.LogWarning(failure.Error, "Policy {Name}'s {Handler} FAILED on {EventType} {EventId} (event {EventNumber} of stream {EventStream}), attempt {Attempt} of {Attempts}. Retrying in {Delay}, from the first handler.",
                        policy.Name, failure.Handler.Name, origin.EventType, origin.EventId, origin.Position, origin.Stream, attempt, retries.Retries + 1, delay)
                    if not (isNull activity) then
                        activity.AddEvent(ActivityEvent("rosetta.policy.retry")).SetTag("rosetta.attempts", attempt + 1) |> ignore
                    do! Task.Delay(delay, cancellationToken).ConfigureAwait(false)
                    attempt <- attempt + 1
                | Error failure ->
                    logger.LogError(failure.Error, "Policy {Name} PARKED {EventType} {EventId} (event {EventNumber} of stream {EventStream}): {Handler} failed on it {Attempts} times. The policy goes on with the next event; replay the parked ones once this is fixed.",
                        policy.Name, origin.EventType, origin.EventId, origin.Position, origin.Stream, failure.Handler.Name, attempt)
                    outcome <- Some (PolicyOutcome.Parked failure.Error)
            return outcome.Value
        }

    member private this.LogSkipped(origin: PolicyOrigin) =
        let level = if SkippedEventTypes.Add origin.EventType then LogLevel.Warning else LogLevel.Debug
        logger.Log(level, "Policy {Name} SKIPPED {EventType} {EventId} (event {EventNumber} of stream {EventStream}): {EventsType} has no case for it.",
            policy.Name, origin.EventType, origin.EventId, origin.Position, origin.Stream, typeof<'TEvents>.Name)

    /// One event: handled by every handler, retried when one fails, and parked once the retries run out or when it
    /// can't be read. Answers what the subscription does with it
    member this.HandleAsync(delivery: PolicyDelivery<'TEvents>, cancellationToken: CancellationToken) : Task<PolicyOutcome> =
        task {
            let started = Stopwatch.GetTimestamp()
            let origin = delivery.Origin
            // Continues the trace of the command that stored the event
            use activity =
                RosettaTelemetry.ActivitySource.StartActivity(
                    sprintf "%s %s" policy.Name origin.EventType, ActivityKind.Consumer, delivery.Trace)
            if not (isNull activity) then
                activity
                    .SetTag("rosetta.policy", policy.Name)
                    .SetTag("rosetta.stream", origin.Stream)
                    .SetTag("rosetta.event", origin.EventType) |> ignore
            let! outcome =
                match delivery.Read with
                | PolicyEventRead.Event event -> this.HandleWithRetriesAsync(event, origin, activity, cancellationToken)
                | PolicyEventRead.Unknown ->
                    this.LogSkipped origin
                    Task.FromResult PolicyOutcome.Skipped
                // Retrying can't make it readable
                | PolicyEventRead.Unreadable error ->
                    logger.LogError(error, "Policy {Name} PARKED {EventType} {EventId} (event {EventNumber} of stream {EventStream}): it can't be read as {EventsType}. The policy goes on with the next event; replay the parked ones once this is fixed.",
                        policy.Name, origin.EventType, origin.EventId, origin.Position, origin.Stream, typeof<'TEvents>.Name)
                    Task.FromResult(PolicyOutcome.Parked error)
            match outcome with
            | PolicyOutcome.Handled ->
                logger.LogDebug("Policy {Name} HANDLED {EventType} {EventId} (event {EventNumber} of stream {EventStream}).",
                    policy.Name, origin.EventType, origin.EventId, origin.Position, origin.Stream)
                PolicyTelemetry.Events.Add(1L, PolicyTag, PolicyTelemetry.OutcomeTag "handled")
                PolicyTelemetry.EventDuration.Record(RosettaTelemetry.SecondsSince started, PolicyTag)
                if not (isNull activity) then activity.SetTag("rosetta.outcome", "handled") |> ignore
            | PolicyOutcome.Skipped ->
                PolicyTelemetry.Events.Add(1L, PolicyTag, PolicyTelemetry.OutcomeTag "skipped")
                if not (isNull activity) then activity.SetTag("rosetta.outcome", "skipped") |> ignore
            | PolicyOutcome.Parked error ->
                CurrentStatus.EventParked()
                PolicyTelemetry.Events.Add(1L, PolicyTag, PolicyTelemetry.OutcomeTag "parked")
                PolicyTelemetry.Parked.Add(1L, PolicyTag)
                if not (isNull activity) then
                    activity.SetTag("rosetta.outcome", "parked").SetStatus(ActivityStatusCode.Error, error.Message).AddException(error) |> ignore
            return outcome
        }

    /// Subscribed: running, with no drops in a row. Unlike a projection's, a policy's subscription doesn't drop on a
    /// failing event (that's parked), and its next event may be long in coming, so subscribing is its progress
    member private this.Subscribed() =
        Failures <- 0
        match CurrentStatus.Subscribed() with
        | PolicyState.Faulted ->
            logger.LogInformation("Policy {Name} on stream {Stream} RECOVERED: it's subscribed again.", policy.Name, policy.Stream)
        | _ -> ()
        logger.LogInformation("Policy {Name} STARTED on stream {Stream} (group {Group}).", policy.Name, policy.Stream, policy.Group)

    member private this.Dropped(error: exn) =
        Failures <- Failures + 1
        PolicyTelemetry.Resubscriptions.Add(1L, PolicyTag)
        CurrentStatus.Failed(Failures, error.Message, retries.FailuresBeforeFaulted) |> ignore
        let delay = retries.Delay Failures
        if Failures = retries.FailuresBeforeFaulted then
            PolicyTelemetry.Faults.Add(1L, PolicyTag)
            logger.LogCritical(error, "Policy {Name} on stream {Stream} is FAULTED: its subscription dropped {Failures} times in a row. It keeps retrying, every {MaxDelay} at most.",
                policy.Name, policy.Stream, Failures, retries.MaxDelay)
        else
            logger.LogError(error, "Policy {Name} on stream {Stream} DROPPED. Subscribing again in {Delay} (failure {Failures} in a row).",
                policy.Name, policy.Stream, delay, Failures)
        delay

    /// Once, before the first subscription: a drop doesn't replay them again. Each parked event goes through HandleAsync,
    /// as a delivered one does (retried, parked again when it still fails). A failure doesn't keep the policy from
    /// subscribing: the events the replay didn't get to stay parked, for the next start
    member private this.ReplayParkedAsync(cancellationToken: CancellationToken) : Task =
        task {
            try
                let handle delivery = this.HandleAsync(delivery, cancellationToken)
                match! subscription.ReplayParkedAsync(handle, cancellationToken).ConfigureAwait(false) with
                | Some replay ->
                    PolicyTelemetry.Replays.Add(1L, PolicyTag, PolicyTelemetry.OutcomeTag "replayed")
                    logger.LogInformation("Policy {Name} REPLAYED its parked events (group {Group} on {Stream}): {Replayed} replayed, {ParkedAgain} parked again.",
                        policy.Name, policy.Group, policy.Stream, replay.Replayed, replay.ParkedAgain)
                | None ->
                    logger.LogDebug("Policy {Name} has no parked events to replay: its group {Group} on {Stream} isn't created yet.",
                        policy.Name, policy.Group, policy.Stream)
            with
            | :? OperationCanceledException when cancellationToken.IsCancellationRequested -> ()
            | error ->
                PolicyTelemetry.Replays.Add(1L, PolicyTag, PolicyTelemetry.OutcomeTag "failed")
                logger.LogWarning(error, "Policy {Name} couldn't finish replaying its parked events (group {Group} on {Stream}); it subscribes anyway. The ones it didn't get to stay parked, for its next start.",
                    policy.Name, policy.Group, policy.Stream)
        } :> Task

    /// What's parked for the policy now, by any instance. A failure leaves the last count: the next one comes soon
    member private this.CountParkedAsync(cancellationToken: CancellationToken) : Task =
        task {
            try
                let! parked = subscription.ParkedCountAsync(cancellationToken).ConfigureAwait(false)
                CurrentStatus.Counted parked
            with
            | :? OperationCanceledException when cancellationToken.IsCancellationRequested -> ()
            | error -> logger.LogDebug(error, "Policy {Name} couldn't count its parked events (group {Group} on {Stream}).", policy.Name, policy.Group, policy.Stream)
        } :> Task

    member private this.CountParkedUntilStoppedAsync(cancellationToken: CancellationToken) : Task =
        task {
            while not cancellationToken.IsCancellationRequested do
                do! this.CountParkedAsync(cancellationToken).ConfigureAwait(false)
                try
                    do! Task.Delay(retries.ParkedCountInterval, cancellationToken).ConfigureAwait(false)
                with :? OperationCanceledException -> ()
        } :> Task

    member this.RunAsync(cancellationToken: CancellationToken) : Task =
        task {
            if policy.ReplayParkedOnStart then
                do! this.ReplayParkedAsync(cancellationToken).ConfigureAwait(false)
            // Until the policy stops: when its subscription ends too
            use stopCounting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            let counting = this.CountParkedUntilStoppedAsync(stopCounting.Token)
            let mutable running = true
            while running && not cancellationToken.IsCancellationRequested do
                let! dropped =
                    task {
                        try
                            do! subscription.RunAsync(
                                    (fun delivery -> this.HandleAsync(delivery, cancellationToken)),
                                    (fun () -> this.Subscribed()),
                                    cancellationToken).ConfigureAwait(false)
                            return None
                        with ex ->
                            return Some ex
                    }
                match dropped with
                | None -> running <- false
                | Some _ when cancellationToken.IsCancellationRequested -> running <- false
                | Some error ->
                    let delay = this.Dropped error
                    try
                        do! Task.Delay(delay, cancellationToken).ConfigureAwait(false)
                    with :? OperationCanceledException ->
                        running <- false
            stopCounting.Cancel()
            do! counting.ConfigureAwait(false)
            if cancellationToken.IsCancellationRequested then
                logger.LogInformation("Policy {Name} on stream {Stream} STOPPED: the application is stopping.", policy.Name, policy.Stream)
        } :> Task

    interface IPolicyRunner with
        member this.Policy = policy
        member this.RunAsync(cancellationToken) = this.RunAsync(cancellationToken)

/// Creates the policies' runners from DI: their handlers, their subscriptions (IPolicySubscriptionFactory),
/// PolicyRetries and PolicyStatuses (or their defaults), and logging
[<AbstractClass; Sealed>]
type PolicyRunners =
    static member private CreateOf<'TEvents when 'TEvents :> IAggregateEvents>(policy: PolicyInfo, handlerTypes: Type[], services: IServiceProvider) : IPolicyRunner =
        let retries =
            match services.GetService(typeof<PolicyRetries>) with
            | :? PolicyRetries as retries -> retries
            | _ -> PolicyRetries.Default
        let statuses =
            match services.GetService(typeof<PolicyStatuses>) with
            | :? PolicyStatuses as statuses -> statuses
            | _ -> PolicyStatuses()
        let logger =
            match services.GetService<ILoggerFactory>() with
            | null -> NullLogger.Instance :> ILogger
            | loggerFactory -> loggerFactory.CreateLogger<PolicyRunner<'TEvents>>() :> ILogger
        let subscription = services.GetRequiredService<IPolicySubscriptionFactory>().Create<'TEvents> policy
        PolicyRunner<'TEvents>(policy, handlerTypes, services, subscription, retries, statuses, logger) :> IPolicyRunner

    /// Each handler, created once in a scope of its own, so a dependency the application didn't register fails now
    /// rather than parking every event
    static member private CheckCreatableAsync(policy: PolicyInfo, handlerTypes: Type[], services: IServiceProvider) =
        task {
            let scope = services.CreateAsyncScope()
            let failure =
                handlerTypes
                |> Array.tryPick (fun handlerType ->
                    try
                        scope.ServiceProvider.GetRequiredService(handlerType) |> ignore
                        None
                    with ex -> Some (handlerType, ex))
            do! scope.DisposeAsync().ConfigureAwait(false)
            match failure with
            | Some (handlerType, ex) ->
                raise (InvalidOperationException(sprintf "Policy %s's %s can't be created from DI: %s" policy.Name handlerType.Name ex.Message, ex))
            | None -> ()
        }

    /// The policy's runner. Fails when the policy has no [<ReactsTo>] or no handler, or when one of its handlers can't
    /// be created from DI
    static member CreateAsync(policyType: Type, services: IServiceProvider) : Task<IPolicyRunner> =
        task {
            let policy = PolicyTypes.InfoOf policyType
            let handlerTypes = PolicyTypes.HandlerTypesOf policyType
            do! PolicyRunners.CheckCreatableAsync(policy, handlerTypes, services).ConfigureAwait(false)
            // The one step that needs reflection: the events DU is only known from the policy type
            let createOf =
                typeof<PolicyRunners>.GetMethod(nameof PolicyRunners.CreateOf, BindingFlags.Static ||| BindingFlags.NonPublic)
                    .MakeGenericMethod(PolicyTypes.EventsTypeOf policyType)
            try
                return createOf.Invoke(null, [| box policy; box handlerTypes; box services |]) :?> IPolicyRunner
            with :? TargetInvocationException as invocation when not (isNull invocation.InnerException) ->
                Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(invocation.InnerException).Throw()
                return Unchecked.defaultof<IPolicyRunner>
        }
