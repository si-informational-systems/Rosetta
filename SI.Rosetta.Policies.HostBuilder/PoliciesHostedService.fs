namespace SI.Rosetta.Policies.HostBuilder

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open SI.Rosetta.Policies

/// Runs every policy until the application stops. A policy whose subscription drops subscribes again on its own, and a
/// failing event is retried, then parked: the other policies and the application keep running, and the
/// "rosetta-policies" health check reports them. Starting fails when a policy's handler can't be created from DI
type PoliciesHostedService(services: IServiceProvider, registration: PoliciesRegistration, logger: ILogger<PoliciesHostedService>) =
    inherit BackgroundService()

    let Runners = List<IPolicyRunner>()

    member private this.StartRunnersAsync(cancellationToken: CancellationToken) = base.StartAsync(cancellationToken)

    /// Creates every runner first, so a handler's missing dependency stops the application from starting
    override this.StartAsync(cancellationToken: CancellationToken) =
        task {
            for policyType in registration.PolicyTypes do
                let! runner = PolicyRunners.CreateAsync(policyType, services).ConfigureAwait(false)
                Runners.Add runner
            do! this.StartRunnersAsync(cancellationToken).ConfigureAwait(false)
        } :> Task

    override this.ExecuteAsync(stoppingToken: CancellationToken) =
        task {
            try
                do! Task.WhenAll(Runners |> Seq.map (fun runner -> runner.RunAsync stoppingToken)).ConfigureAwait(false)
            with
            | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
            // Not a policy's failure (those are each handled where they happen): something unexpected
            | ex -> logger.LogCritical(ex, "Policies FAILED.")
        }
