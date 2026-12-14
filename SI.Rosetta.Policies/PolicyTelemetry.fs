namespace SI.Rosetta.Policies

open SI.Rosetta.Common

/// The policies' instruments, in Rosetta's Meter (RosettaTelemetry.Meter, "SI.Rosetta")
module internal PolicyTelemetry =
    /// Events policies received, by policy and outcome (handled, skipped, parked)
    let Events = RosettaTelemetry.Meter.CreateCounter<int64>("rosetta.policy.events", "{event}", "Events policies received")
    let EventDuration = RosettaTelemetry.Meter.CreateHistogram<double>("rosetta.policy.event.duration", "s", "How long policies' handlers took to handle an event")
    /// Events parked after their retries ran out, by policy
    let Parked = RosettaTelemetry.Meter.CreateCounter<int64>("rosetta.policy.parked", "{event}", "Events policies parked")
    /// Times policy subscriptions dropped and resubscribed, by policy
    let Resubscriptions = RosettaTelemetry.Meter.CreateCounter<int64>("rosetta.policy.resubscriptions", "{resubscription}", "Policy resubscriptions")
    /// Replays of policies' parked events asked for on start ([<ReactsTo(…, ReplayParkedOnStart = true)>]), by policy
    /// and outcome (replayed, failed)
    let Replays = RosettaTelemetry.Meter.CreateCounter<int64>("rosetta.policy.replays", "{replay}", "Replays of policies' parked events asked for on start")
    /// Times policies faulted (their subscription dropped again and again), by policy
    let Faults = RosettaTelemetry.Meter.CreateCounter<int64>("rosetta.policy.faults", "{fault}", "Policies that faulted")

    let PolicyTag (name: string) = RosettaTelemetry.Tag "rosetta.policy" name
    let OutcomeTag (outcome: string) = RosettaTelemetry.Tag "rosetta.outcome" outcome
