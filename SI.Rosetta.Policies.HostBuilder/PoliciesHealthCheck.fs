namespace SI.Rosetta.Policies.HostBuilder

open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Diagnostics.HealthChecks
open SI.Rosetta.Policies

/// Every policy's status: Healthy when they all run, Degraded while one starts or subscribes again after a drop,
/// Unhealthy (the registration's failure status) when one is faulted (dropping again and again). Parked events don't
/// change it: they're in Data, and counted by rosetta.policy.parked. Each policy's name, state, stream, group, drops in
/// a row, last error, parked events and since when is in Data
type PoliciesHealthCheck(statuses: PolicyStatuses) =

    /// The health a policy in the state gives
    static member HealthOf(state: PolicyState, failureStatus: HealthStatus) =
        match state with
        | PolicyState.Running -> HealthStatus.Healthy
        | PolicyState.Starting
        | PolicyState.Retrying -> HealthStatus.Degraded
        | PolicyState.Faulted -> failureStatus

    member this.Check(failureStatus: HealthStatus) =
        let all = statuses.All
        let data = Dictionary<string, obj>()
        for status in all do
            data.[status.Name] <-
                dict [
                    "state", box (string status.State)
                    "stream", box status.Stream
                    "group", box status.Group
                    "consecutiveFailures", box status.ConsecutiveFailures
                    "lastError", box status.LastError
                    "parked", box status.Parked
                    "since", box status.Since ]
                |> box
        let health =
            if all.Count = 0 then HealthStatus.Healthy
            else all |> Seq.map (fun status -> PoliciesHealthCheck.HealthOf(status.State, failureStatus)) |> Seq.min
        let notRunning =
            all
            |> Seq.filter (fun status -> status.State <> PolicyState.Running)
            |> Seq.map (fun status -> sprintf "%s %s" status.Name ((string status.State).ToLowerInvariant()))
            |> Seq.toList
        let description =
            match all.Count, notRunning with
            | 0, _ -> "No policies have started yet."
            | count, [] -> sprintf "%d policies running." count
            | count, others -> sprintf "%d policies: %s." count (String.concat ", " others)
        HealthCheckResult(health, description, null, data)

    interface IHealthCheck with
        member this.CheckHealthAsync(context, _cancellationToken) =
            let failureStatus = if isNull context || isNull context.Registration then HealthStatus.Unhealthy else context.Registration.FailureStatus
            Task.FromResult(this.Check failureStatus)

/// services.AddHealthChecks().AddRosettaPolicies()
[<Extension; AbstractClass; Sealed>]
type PoliciesHealthChecksExtensions =
    /// The "rosetta-policies" health check: every policy's status (see PoliciesHealthCheck). Needs policies registered
    /// with UsePolicies/AddPolicies
    [<Extension>]
    static member AddRosettaPolicies(
        builder: IHealthChecksBuilder,
        [<Optional; DefaultParameterValue("rosetta-policies")>] name: string,
        [<Optional; DefaultParameterValue(null: IEnumerable<string>)>] tags: IEnumerable<string>) =
        builder.Add(
            HealthCheckRegistration(
                name,
                (fun services -> PoliciesHealthCheck(services.GetRequiredService<PolicyStatuses>()) :> IHealthCheck),
                System.Nullable<HealthStatus>(),
                tags))
