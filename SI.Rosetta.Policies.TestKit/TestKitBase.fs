namespace SI.Rosetta.Policies.TestKit

open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.FSharp.Reflection
open Xunit.Sdk
open SI.Rosetta.Common
open SI.Rosetta.Policies

/// Given the events a policy reacts to, its handlers handle them in memory, as Rosetta runs them: one event at a time,
/// in order, each to every handler the policy declares, in their order, resolved from DI in a scope of its own. The test
/// then asserts on the services it gave them in ConfigureServices (a fake bus that records what it was sent). Neither
/// KurrentDB nor a subscription takes part
[<AbstractClass>]
type TestKitBase<'TPolicy, 'THandler, 'TEvents
    when 'TPolicy :> Policy<'TEvents>
    and 'THandler :> IPolicyHandler<'TEvents> and 'THandler : not struct
    and 'TEvents :> IAggregateEvents>() as this =
    let HandedOrigins = List<PolicyOrigin>()
    // Each stream's events so far, for their positions in it
    let StreamLengths = Dictionary<string, uint64>()

    let LazyServices =
        lazy (
            let services = ServiceCollection()
            services.AddTransient<'THandler>() |> ignore
            this.ConfigureServices services
            services.BuildServiceProvider())

    /// Declared as Rosetta requires, with 'THandler among its handlers
    let LazyPolicy =
        lazy (
            let policyType = typeof<'TPolicy>
            let policy =
                try PolicyTypes.InfoOf policyType
                with :? InvalidOperationException as invalid -> raise (XunitException(sprintf "[TEST INVALID] %s" invalid.Message))
            let handlerTypes = PolicyTypes.HandlerTypesOf policyType
            if not (handlerTypes |> Array.contains typeof<'THandler>) then
                raise (XunitException(sprintf "[TEST INVALID] %s doesn't declare IAmHandledBy<%s, %s>." policyType.Name typeof<'THandler>.Name typeof<'TEvents>.Name))
            policy, handlerTypes)

    /// The stream an event is stored in: its record's Id
    static let StreamOf (event: 'TEvents) =
        let _, fields = FSharpValue.GetUnionFields(event, event.GetType(), true)
        match fields with
        | [| record |] when not (isNull record) ->
            match record.GetType().GetProperty("Id") with
            | null -> String.Empty
            | id -> match id.GetValue record with :? string as stream -> stream | _ -> String.Empty
        | _ -> String.Empty

    /// Register the handlers' dependencies (fakes the test asserts on), and the policy's other handlers
    abstract ConfigureServices: services: IServiceCollection -> unit
    default _.ConfigureServices(_services: IServiceCollection) = ()

    /// The services the handlers are resolved from: what ConfigureServices registered
    member this.Services = LazyServices.Value :> IServiceProvider

    /// The origin 'THandler was handed with each Given event, in order: its EventId, and CommandId for the ids of the
    /// commands it sends
    member this.Origins = HandedOrigins :> IReadOnlyList<PolicyOrigin>

    /// Hands the events to the policy's handlers, one at a time, in order. A handler that throws fails it with its exception
    member this.Given([<ParamArray>] events: 'TEvents[]) : Task =
        task {
            let policy, handlerTypes = LazyPolicy.Value
            for event in events do
                let stream = StreamOf event
                let position = match StreamLengths.TryGetValue stream with | true, length -> length | false, _ -> 0UL
                StreamLengths.[stream] <- position + 1UL
                let origin =
                    { Policy = policy.Name
                      Handler = String.Empty
                      EventType = fst (EventEncoding.Encode event)
                      EventId = Guid.NewGuid()
                      Stream = stream
                      Position = position }
                let scope = LazyServices.Value.CreateAsyncScope()
                for handlerType in handlerTypes do
                    let handed = { origin with Handler = handlerType.Name }
                    if handlerType = typeof<'THandler> then HandedOrigins.Add handed
                    let handler = scope.ServiceProvider.GetRequiredService(handlerType) :?> IPolicyHandler<'TEvents>
                    do! handler.Handle(event, handed).ConfigureAwait(false)
                do! scope.DisposeAsync().ConfigureAwait(false)
        }

    interface IAsyncDisposable with
        member this.DisposeAsync() =
            if LazyServices.IsValueCreated then LazyServices.Value.DisposeAsync() else ValueTask.CompletedTask
