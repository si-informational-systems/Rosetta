namespace SI.Rosetta.Policies.UnitTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics.Metrics
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Diagnostics.HealthChecks
open Xunit
open SI.Rosetta.Common
open SI.Rosetta.Policies
open SI.Rosetta.Policies.HostBuilder

type PolicyRetriesTests() =
    [<Fact>]
    member this.``An event is retried 3 times, after 1, 2 and 4 s``() =
        let retries = PolicyRetries.Default
        Assert.Equal(3, retries.Retries)
        Assert.Equal<float list>([ 1.0; 2.0; 4.0 ], [ for attempt in 1 .. retries.Retries -> (retries.Delay attempt).TotalSeconds ])

    [<Fact>]
    member this.``A dropped subscription waits 1, 2, 4, 8, 16 s, then 30 s each, and is Faulted from its 5th drop``() =
        let delays = [ for attempt in 1 .. 8 -> PolicyRetries.Default.Delay(attempt).TotalSeconds ]
        Assert.Equal<float list>([ 1.0; 2.0; 4.0; 8.0; 16.0; 30.0; 30.0; 30.0 ], delays)
        Assert.Equal(5, PolicyRetries.Default.FailuresBeforeFaulted)
        Assert.Equal(TimeSpan.FromSeconds 30.0, PolicyRetries.Default.Delay 1000)

type PoliciesHealthCheckTests() =
    let Statuses = PolicyStatuses()
    let HealthCheck = PoliciesHealthCheck(Statuses)

    [<Fact>]
    member this.``Healthy while every policy runs, whatever it parked``() =
        Statuses.Of("Voucher", "$ce-Reservations", "Voucher").Subscribed() |> ignore
        let loyalty = Statuses.Of("Loyalty", "$ce-Reservations", "Loyalty")
        loyalty.Subscribed() |> ignore
        loyalty.EventParked()

        let result = HealthCheck.Check HealthStatus.Unhealthy

        Assert.Equal(HealthStatus.Healthy, result.Status)
        Assert.Equal("2 policies running.", result.Description)
        Assert.Equal(box 1L, (result.Data.["Loyalty"] :?> IDictionary<string, obj>).["parked"])

    [<Fact>]
    member this.``Degraded while one subscribes again``() =
        Statuses.Of("Voucher", "$ce-Reservations", "Voucher").Subscribed() |> ignore
        Statuses.Of("Loyalty", "$ce-Reservations", "Loyalty").Failed(1, "dropped", 5) |> ignore

        let result = HealthCheck.Check HealthStatus.Unhealthy

        Assert.Equal(HealthStatus.Degraded, result.Status)
        Assert.Equal("2 policies: Loyalty retrying.", result.Description)

    [<Fact>]
    member this.``The registration's failure status when one is faulted, with each policy in Data``() =
        Statuses.Of("Voucher", "$ce-Reservations", "Vouchers").Failed(5, "KurrentDB is unavailable", 5) |> ignore

        let result = HealthCheck.Check HealthStatus.Unhealthy

        Assert.Equal(HealthStatus.Unhealthy, result.Status)
        let voucher = result.Data.["Voucher"] :?> IDictionary<string, obj>
        Assert.Equal(box "Faulted", voucher.["state"])
        Assert.Equal(box "$ce-Reservations", voucher.["stream"])
        Assert.Equal(box "Vouchers", voucher.["group"])
        Assert.Equal(box 5, voucher.["consecutiveFailures"])
        Assert.Equal(box "KurrentDB is unavailable", voucher.["lastError"])
        Assert.Equal(HealthStatus.Degraded, (HealthCheck.Check HealthStatus.Degraded).Status)

    [<Fact>]
    member this.``Healthy before any policy starts``() =
        Assert.Equal(HealthStatus.Healthy, (HealthCheck.Check HealthStatus.Unhealthy).Status)

    [<Fact>]
    member this.``AddRosettaPolicies registers the rosetta-policies check``() =
        let services = ServiceCollection()
        services.AddSingleton(Statuses).AddHealthChecks().AddRosettaPolicies() |> ignore
        use provider = services.BuildServiceProvider()

        let options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>()

        Assert.Contains(options.Value.Registrations, fun registration -> registration.Name = "rosetta-policies")

type PoliciesUnhealthyGaugeTests() =
    [<Fact>]
    member this.``The gauge reports 1 for a faulted policy and 0 for the others``() =
        let statuses = PolicyStatuses()
        let suffix = Guid.NewGuid().ToString("N")
        statuses.Of("Faulted-" + suffix, "$ce-A", "A").Failed(5, "dropped", 5) |> ignore
        statuses.Of("Retrying-" + suffix, "$ce-B", "B").Failed(1, "dropped", 5) |> ignore
        statuses.Of("Running-" + suffix, "$ce-C", "C").Subscribed() |> ignore
        let measured = ConcurrentDictionary<string, int * string>()
        use listener = new MeterListener()
        listener.InstrumentPublished <- fun instrument listener ->
            if instrument.Meter.Name = RosettaTelemetry.Name && instrument.Name = "rosetta.policies.unhealthy" then
                listener.EnableMeasurementEvents(instrument)
        listener.SetMeasurementEventCallback<int>(fun _ value tags _ ->
            let tagged = tags.ToArray()
            let tag name = tagged |> Array.find (fun tag -> tag.Key = name) |> fun tag -> string tag.Value
            let policy = tag "rosetta.policy"
            if policy.EndsWith suffix then
                measured.[policy] <- (value, tag "rosetta.state"))
        listener.Start()

        listener.RecordObservableInstruments()

        Assert.Equal((1, "faulted"), measured.["Faulted-" + suffix])
        Assert.Equal((0, "retrying"), measured.["Retrying-" + suffix])
        Assert.Equal((0, "running"), measured.["Running-" + suffix])
