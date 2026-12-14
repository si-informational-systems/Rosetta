namespace SI.Rosetta.Policies

open System
open System.Reflection
open System.Threading.Tasks
open SI.Rosetta.Common

/// Reacts to one of the policy's events: sends a command to a bus, runs it on an Aggregate Handler, calls a service.
/// Resolved from DI for each event, as a transient, so it takes whatever services it needs. When it throws, the event is
/// handled again by every handler of the policy, from the first, so a handler must be idempotent
type IPolicyHandler<'TEvents when 'TEvents :> IAggregateEvents> =
    abstract member Handle: event: 'TEvents * origin: PolicyOrigin -> Task

/// A policy, as registration sees it
type IPolicy = interface end

/// A policy of 'TEvents: Policy<'TEvents> implements it
type IPolicyOf<'TEvents when 'TEvents :> IAggregateEvents> =
    /// The events DU the policy reacts to. A member, not an empty marker: an IAmHandledBy of another DU compiles only when
    /// nothing is left for the policy to implement, and Policy<'TEvents> implements this for its own DU only
    abstract member EventsType: Type

/// Declares a handler of the policy, in the order they run. Only a policy of 'TEvents can declare it: a handler of another
/// events DU fails to compile on this declaration, with FS0366 "No implementation was given for 'abstract IPolicyOf.EventsType…'"
type IAmHandledBy<'THandler, 'TEvents
    when 'THandler :> IPolicyHandler<'TEvents>
    and 'TEvents :> IAggregateEvents> =
    inherit IPolicyOf<'TEvents>

/// A policy: the stream its [<ReactsTo>] names, and the handlers its IAmHandledBy declare, which react to its events.
/// Only a declaration: Rosetta reads its attribute and interfaces, and never creates it. An event its DU has no case for
/// is skipped
[<AbstractClass>]
type Policy<'TEvents when 'TEvents :> IAggregateEvents>() =
    interface IPolicy

    interface IPolicyOf<'TEvents> with
        member this.EventsType = typeof<'TEvents>

/// A policy as it runs: its name, the stream it reacts to, its persistent subscription group, and whether its parked
/// events are replayed when the application starts
type PolicyInfo =
    { /// The policy's type name without "Policy": VoucherPolicy is Voucher
      Name: string
      Stream: string
      /// The policy's name, unless its [<ReactsTo>] names another
      Group: string
      ReplayParkedOnStart: bool }

/// The policy types, and what they declare
module PolicyTypes =
    let private Suffix = "Policy"

    let private IsPolicyHandlerInterface (i: Type) =
        i.IsGenericType && i.GetGenericTypeDefinition() = typedefof<IPolicyHandler<_>>

    /// Whether the type is a policy that can run: a class that inherits Policy<'TEvents>, and isn't generic
    let IsPolicy (t: Type) =
        t.IsClass && not t.IsAbstract && not t.ContainsGenericParameters && typeof<IPolicy>.IsAssignableFrom t

    /// Whether the type is a policy handler that can be created
    let IsPolicyHandler (t: Type) =
        t.IsClass && not t.IsAbstract && not t.ContainsGenericParameters && (t.GetInterfaces() |> Array.exists IsPolicyHandlerInterface)

    /// The type name without a trailing "Policy" (nor a generic type's arity)
    let NameOf (policyType: Type) =
        let name = match policyType.Name.IndexOf '`' with -1 -> policyType.Name | arity -> policyType.Name.Substring(0, arity)
        if name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.Ordinal) then name.Substring(0, name.Length - Suffix.Length)
        else name

    /// The events DU the policy type reacts to
    let EventsTypeOf (policyType: Type) =
        let rec policyBase (t: Type) =
            match t with
            | null -> None
            | t when t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Policy<_>> -> Some t
            | t -> policyBase t.BaseType
        match policyBase policyType with
        | Some policy -> policy.GetGenericArguments().[0]
        | None -> raise (ArgumentException(sprintf "%s isn't a policy: it doesn't inherit Policy<'TEvents>." policyType.Name))

    /// The handlers the policy declares with IAmHandledBy, in the order it declares them, which is the order they run in
    let HandlerTypesOf (policyType: Type) =
        DeclaredInterfaces.Of typedefof<IAmHandledBy<_, _>> policyType
        |> Array.map (fun i -> i.GetGenericArguments().[0])

    /// Its name, stream and group. A policy without [<ReactsTo>], with an empty stream or group, or without a handler
    /// fails here
    let InfoOf (policyType: Type) =
        EventsTypeOf policyType |> ignore
        let name = NameOf policyType
        if (HandlerTypesOf policyType).Length = 0 then
            raise (InvalidOperationException(
                sprintf "Policy %s declares no handler: add an IAmHandledBy<Handler, %s> for each handler that reacts to its events." policyType.Name (EventsTypeOf policyType).Name))
        match box (policyType.GetCustomAttribute<ReactsTo>()) with
        | :? ReactsTo as reactsTo when String.IsNullOrWhiteSpace reactsTo.Stream ->
            raise (InvalidOperationException(sprintf "Policy %s's [<ReactsTo>] names no stream." policyType.Name))
        | :? ReactsTo as reactsTo when not (isNull reactsTo.Group) && String.IsNullOrWhiteSpace reactsTo.Group ->
            raise (InvalidOperationException(sprintf "Policy %s's [<ReactsTo>] names an empty Group: leave it out to use the policy's name." policyType.Name))
        | :? ReactsTo as reactsTo ->
            { Name = name
              Stream = reactsTo.Stream
              Group = if isNull reactsTo.Group then name else reactsTo.Group
              ReplayParkedOnStart = reactsTo.ReplayParkedOnStart }
        | _ ->
            raise (InvalidOperationException(
                sprintf "Policy %s has no [<ReactsTo(\"…\")>]: name the stream it reacts to, e.g. [<ReactsTo(\"$ce-Reservations\")>]." policyType.Name))

    /// The policies in the assembly
    let In (assembly: Assembly) =
        assembly.GetTypes() |> Array.filter IsPolicy

    /// The policy handlers in the assembly
    let HandlerTypesIn (assembly: Assembly) =
        assembly.GetTypes() |> Array.filter IsPolicyHandler

    /// Two policies in one group of a stream would share its events, each reacting to some: refused
    let CheckOneGroupEach (policyTypes: Type seq) =
        policyTypes
        |> Seq.map (fun t -> t, InfoOf t)
        |> Seq.groupBy (fun (_, info) -> info.Stream, info.Group)
        |> Seq.iter (fun ((stream, group), policies) ->
            match Seq.toList policies with
            | [] | [ _ ] -> ()
            | policies ->
                raise (InvalidOperationException(
                    sprintf "Policies %s are in the same group %s of %s, so each would react to only some of its events: give each its own [<ReactsTo(…, Group = …)>]."
                        (policies |> List.map (fun (t, _) -> t.Name) |> String.concat " and ") group stream)))
