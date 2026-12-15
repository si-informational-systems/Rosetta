namespace SI.Rosetta.Policies

open System

/// How a policy retries: an event one of its handlers failed on, before it's parked, and a dropped subscription, before it
/// counts as faulted; and how often it counts its parked events. Register your own before UsePolicies to change it
type PolicyRetries =
    { /// An event's attempts after the first, before it's parked; 0 parks it at its first failure
      Retries: int
      /// The wait before the first retry, doubled for each one after it
      InitialDelay: TimeSpan
      /// The longest wait between retries
      MaxDelay: TimeSpan
      /// Drops in a row, without subscribing again in between, from which the policy is Faulted
      FailuresBeforeFaulted: int
      /// How often the events parked for the policy in the store are counted (PolicyStatus.ParkedNow and the
      /// rosetta.policy.parked_events gauge), by any instance
      ParkedCountInterval: TimeSpan }

    /// An event: 3 retries, after 1, 2 and 4 s, well inside KurrentDB's 30 s message timeout. A dropped subscription:
    /// 1, 2, 4, 8, 16, then 30 s each, Faulted from the 5th drop in a row. The parked events: counted every 15 s
    static member Default =
        { Retries = 3
          InitialDelay = TimeSpan.FromSeconds 1.0
          MaxDelay = TimeSpan.FromSeconds 30.0
          FailuresBeforeFaulted = 5
          ParkedCountInterval = TimeSpan.FromSeconds 15.0 }

    /// The wait after failure number attempt (1 for the first)
    member this.Delay(attempt: int) =
        let doublings = min (max (attempt - 1) 0) 30
        let ticks = this.InitialDelay.Ticks * (1L <<< doublings)
        if ticks <= 0L || ticks > this.MaxDelay.Ticks then this.MaxDelay else TimeSpan.FromTicks ticks
