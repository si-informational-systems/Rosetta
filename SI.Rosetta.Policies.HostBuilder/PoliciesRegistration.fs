namespace SI.Rosetta.Policies.HostBuilder

open System
open System.Collections.Generic
open System.Reflection
open SI.Rosetta.Policies

/// The policies to run: named one by one, found in assemblies, or both. Each runs once. A named policy's handlers are the
/// ones it declares with IAmHandledBy; an assembly's are all the policy handlers in it. Every handler is registered once,
/// as a transient service of its own type, resolved for every event
[<Sealed>]
type PoliciesRegistration internal () =
    let Named = List<Type>()
    let Scanned = List<Assembly>()

    /// The policy, with the handlers it declares. One without [<ReactsTo>] or without a handler fails here
    member this.Policy<'TPolicy when 'TPolicy :> IPolicy and 'TPolicy : not struct>() =
        PolicyTypes.InfoOf typeof<'TPolicy> |> ignore
        if not (Named.Contains typeof<'TPolicy>) then
            Named.Add typeof<'TPolicy>

    /// Every policy in the assembly, and every policy handler
    member this.FromAssembly(assembly: Assembly) =
        if isNull assembly then nullArg (nameof assembly)
        if not (Scanned.Contains assembly) then
            Scanned.Add assembly

    /// Every policy in the assembly that holds 'T, and every policy handler
    member this.FromAssemblyOf<'T>() =
        this.FromAssembly typeof<'T>.Assembly

    /// The policies that run, each once: the named ones, then the ones in the assemblies that weren't named
    member this.PolicyTypes : IReadOnlyList<Type> =
        Seq.append Named (Scanned |> Seq.collect PolicyTypes.In)
        |> Seq.distinct
        |> Seq.toArray
        :> IReadOnlyList<Type>

    /// Every policy handler, each once: the ones in the assemblies, and the ones the named policies declare
    member this.HandlerTypes : IReadOnlyList<Type> =
        Seq.append
            (Scanned |> Seq.collect PolicyTypes.HandlerTypesIn)
            (Named |> Seq.collect PolicyTypes.HandlerTypesOf)
        |> Seq.distinct
        |> Seq.toArray
        :> IReadOnlyList<Type>

    /// The policies register adds
    static member internal Of(register: Action<PoliciesRegistration>) =
        if isNull register then nullArg (nameof register)
        let registration = PoliciesRegistration()
        register.Invoke registration
        registration

    static member internal OfAssembly(assembly: Assembly) =
        PoliciesRegistration.Of(fun registration -> registration.FromAssembly assembly)
