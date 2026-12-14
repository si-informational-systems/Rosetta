namespace SI.Rosetta.Common

open System

module DeclaredInterfaces =
    /// The type's interfaces that are constructions of genericDefinition (IAmHandledBy<_, _>), in the order the type
    /// declares them. Reflection promises no order, and the F# compiler lists a type's interfaces last declared first,
    /// so an F# type's are turned around
    let Of (genericDefinition: Type) (t: Type) : Type[] =
        let declared =
            t.GetInterfaces()
            |> Array.filter (fun i -> i.IsGenericType && i.GetGenericTypeDefinition() = genericDefinition)
        if t.IsDefined(typeof<CompilationMappingAttribute>, false) then Array.rev declared else declared
