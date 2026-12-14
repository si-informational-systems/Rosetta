namespace SI.Rosetta.Projections.UnitTests

open System
open Microsoft.Extensions.DependencyInjection
open Xunit
open SI.Rosetta.Projections
open SI.Rosetta.Projections.TestKit

/// The handlers that ran on an organization's events, in order
[<CLIMutable>]
type HandlerJournal = { Id: string; Handlers: string list }

module HandlerJournals =
    let Append (store: INoSqlStore) (event: OrganizationEvents) (handler: string) =
        task {
            let id = match event with OrganizationEvents.Registered e -> e.Id | OrganizationEvents.NameChanged e -> e.Id
            let! journal = store.LoadAsync<HandlerJournal>(id)
            let handlers = if isNull (box journal) then [] else journal.Handlers
            do! store.StoreAsync({ Id = id; Handlers = handlers @ [ handler ] })
        }

/// Three handlers, declared first to third. Run by its test only, so the assembly's registration tests leave it alone
[<DisabledProjection; HandlesStream(OrganizationStream)>]
type JournaledOrganizationProjection() =
    inherit Projection<OrganizationEvents>()
    interface IAmHandledBy<FirstJournalHandler, OrganizationEvents>
    interface IAmHandledBy<SecondJournalHandler, OrganizationEvents>
    interface IAmHandledBy<ThirdJournalHandler, OrganizationEvents>

and FirstJournalHandler(store: INoSqlStore) =
    interface IProjectionHandler<OrganizationEvents> with
        member this.Handle(event, _checkpoint) = HandlerJournals.Append store event "first"

and SecondJournalHandler(store: INoSqlStore) =
    interface IProjectionHandler<OrganizationEvents> with
        member this.Handle(event, _checkpoint) = HandlerJournals.Append store event "second"

and ThirdJournalHandler(store: INoSqlStore) =
    interface IProjectionHandler<OrganizationEvents> with
        member this.Handle(event, _checkpoint) = HandlerJournals.Append store event "third"

type HandlerOrderTests() =
    inherit TestKitBase<JournaledOrganizationProjection, FirstJournalHandler, OrganizationEvents>()

    override this.ConfigureServices(services) =
        services.AddTransient<SecondJournalHandler>().AddTransient<ThirdJournalHandler>() |> ignore

    [<Fact>]
    member this.``An F# projection's handlers run in the order it declares them``() =
        task {
            do! this.Given(OrganizationEvents.Registered { Id = "Organizations-1"; Name = "Rosetta"; DateRegistered = DateTime.MinValue })
            do! this.Then({ Id = "Organizations-1"; Handlers = [ "first"; "second"; "third" ] } : HandlerJournal)
        }
