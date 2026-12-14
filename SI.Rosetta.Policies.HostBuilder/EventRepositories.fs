namespace SI.Rosetta.Policies.HostBuilder

// The event stores policies can react to: a closed set, as the base can't be inherited outside Rosetta (internal
// constructor) and the stores can't be inherited at all (sealed)

/// The event stores
type EventRepository internal () = class end

[<Sealed>]
type KurrentDB() =
    inherit EventRepository()
