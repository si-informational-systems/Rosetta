namespace SI.Rosetta.Policies.UnitTests

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Xunit
open SI.Rosetta.Policies
open SI.Rosetta.Policies.HostBuilder

type PoliciesRegistrationTests() =
    let Settings = dict [ "KurrentDB:ConnectionString", "kurrentdb://localhost:2113?tls=false" ]

    // Nothing connects while the services are only registered and resolved: the KurrentDB clients connect on first use
    let CreateBuilder () =
        let builder = Host.CreateApplicationBuilder(HostApplicationBuilderSettings(DisableDefaults = true))
        builder.Configuration.AddInMemoryCollection(Settings) |> ignore
        builder

    let Configuration () = ConfigurationBuilder().AddInMemoryCollection(Settings).Build()

    let VoucherDependencies (services: IServiceCollection) =
        services.AddSingleton<IVoucherRules, GroupsEarnVouchers>().AddSingleton<FakeBus>() |> ignore

    [<Fact>]
    member this.``A named policy runs, with the handlers it declares registered as transients``() =
        let builder = CreateBuilder()
        VoucherDependencies builder.Services
        let mutable registration = Unchecked.defaultof<PoliciesRegistration>

        builder.UsePolicies<KurrentDB>(fun policies ->
            policies.Policy<VoucherPolicy>()
            registration <- policies) |> ignore

        Assert.Equal<Type>([ typeof<VoucherPolicy> ], registration.PolicyTypes)
        Assert.Equal<Type>([ typeof<VoucherPolicyHandler> ], registration.HandlerTypes)
        use host = builder.Build()
        Assert.Contains(host.Services.GetServices<IHostedService>(), fun service -> service :? PoliciesHostedService)
        let handler = host.Services.GetRequiredService<VoucherPolicyHandler>()
        Assert.NotSame(handler, host.Services.GetRequiredService<VoucherPolicyHandler>())

    [<Fact>]
    member this.``A policy both named and found in an assembly runs once, and so is each handler registered``() =
        let services = ServiceCollection()
        let mutable registration = Unchecked.defaultof<PoliciesRegistration>

        services.AddPolicies<KurrentDB>(Configuration(), fun policies ->
            policies.Policy<VoucherPolicy>()
            policies.FromAssemblyOf<VoucherPolicy>()
            policies.FromAssembly typeof<VoucherPolicy>.Assembly
            registration <- policies) |> ignore

        // The generic ones aren't found: they can't run
        Assert.Equal<Type>([ typeof<VoucherPolicy>; typeof<GreetingPolicy> ], registration.PolicyTypes)
        Assert.Single(services, fun descriptor -> descriptor.ServiceType = typeof<VoucherPolicyHandler>) |> ignore
        Assert.Single(services, fun descriptor -> descriptor.ServiceType = typeof<GreetByTextHandler>) |> ignore

    [<Fact>]
    member this.``Policies and their handlers can be found in an assembly on an IServiceCollection``() =
        let services = ServiceCollection()

        services.AddPolicies<KurrentDB>(Configuration(), typeof<VoucherPolicy>.Assembly) |> ignore

        for handler in [ typeof<VoucherPolicyHandler>; typeof<GreetByMailHandler>; typeof<GreetByTextHandler> ] do
            Assert.Single(services, fun descriptor -> descriptor.ServiceType = handler && descriptor.Lifetime = ServiceLifetime.Transient) |> ignore
        // A policy is only a declaration: nothing creates it
        Assert.DoesNotContain(services, fun descriptor -> descriptor.ServiceType = typeof<VoucherPolicy>)

    [<Fact>]
    member this.``Policies can be named on an IHostBuilder``() =
        let hostBuilder =
            HostBuilder()
                .ConfigureAppConfiguration(fun configuration -> configuration.AddInMemoryCollection(Settings) |> ignore)
                .ConfigureServices(fun services -> VoucherDependencies services)

        hostBuilder.UsePolicies<KurrentDB>(fun policies -> policies.Policy<VoucherPolicy>()) |> ignore

        use host = hostBuilder.Build()
        Assert.NotNull(host.Services.GetRequiredService<VoucherPolicyHandler>())

    [<Fact>]
    member this.``A policy without [<ReactsTo>] fails when it's named``() =
        let error =
            Assert.Throws<InvalidOperationException>(fun () ->
                CreateBuilder().UsePolicies<KurrentDB>(fun policies -> policies.Policy<StreamlessPolicy<int>>()) |> ignore)

        Assert.Contains("StreamlessPolicy", error.Message)

    [<Fact>]
    member this.``A policy without a handler fails when it's named``() =
        let error =
            Assert.Throws<InvalidOperationException>(fun () ->
                CreateBuilder().UsePolicies<KurrentDB>(fun policies -> policies.Policy<HandlerlessPolicy<int>>()) |> ignore)

        Assert.Contains("declares no handler", error.Message)

    [<Fact>]
    member this.``Two policies in one group of a stream fail at registration``() =
        let error =
            Assert.Throws<InvalidOperationException>(fun () ->
                CreateBuilder().UsePolicies<KurrentDB>(fun policies ->
                    policies.Policy<VoucherPolicy>()
                    policies.Policy<VoucherTwinPolicy<int>>()) |> ignore)

        Assert.Contains("same group Voucher of $ce-Reservations", error.Message)

    [<Fact>]
    member this.``Policies can be added only once``() =
        let builder = CreateBuilder()
        builder.UsePolicies<KurrentDB>(typeof<VoucherPolicy>.Assembly) |> ignore

        Assert.Throws<InvalidOperationException>(fun () ->
            builder.UsePolicies<KurrentDB>(typeof<VoucherPolicy>.Assembly) |> ignore) |> ignore

    [<Fact>]
    member this.``A handler whose dependencies aren't registered stops the application from starting``() =
        task {
            let builder = CreateBuilder()
            // IVoucherRules and FakeBus aren't registered
            builder.UsePolicies<KurrentDB>(fun policies -> policies.Policy<VoucherPolicy>()) |> ignore
            use host = builder.Build()

            let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> host.StartAsync())

            Assert.StartsWith("Policy Voucher's VoucherPolicyHandler can't be created from DI", error.Message)
            Assert.Contains("IVoucherRules", error.Message)
        }

    [<Fact>]
    member this.``Policies start and stop on a plain IServiceCollection, without logging``() =
        task {
            let services = ServiceCollection()
            VoucherDependencies services
            // Nothing listens there: the policy keeps subscribing again until it's stopped
            let configuration = ConfigurationBuilder().AddInMemoryCollection(dict [ "KurrentDB:ConnectionString", "kurrentdb://localhost:1?tls=false" ]).Build()
            services.AddPolicies<KurrentDB>(configuration, fun policies -> policies.Policy<VoucherPolicy>()) |> ignore
            use provider = services.BuildServiceProvider()
            let hosted = provider.GetServices<IHostedService>() |> Seq.exactlyOne

            do! hosted.StartAsync(CancellationToken.None)
            do! hosted.StopAsync(CancellationToken.None)

            Assert.IsType<PoliciesHostedService>(hosted) |> ignore
        }

    [<Fact>]
    member this.``The policies packages depend on neither Aggregates nor Projections``() =
        let packages =
            [ typeof<IPolicy>.Assembly
              typeof<SI.Rosetta.Policies.KurrentDB.KurrentDBPolicySubscriptionFactory>.Assembly
              typeof<PoliciesRegistration>.Assembly
              typeof<SI.Rosetta.Policies.TestKit.TestKitBase<VoucherPolicy, VoucherPolicyHandler, ReservationEvents>>.Assembly ]

        for package in packages do
            for referenced in package.GetReferencedAssemblies() do
                Assert.False(
                    referenced.Name.StartsWith "SI.Rosetta.Aggregates" || referenced.Name.StartsWith "SI.Rosetta.Projections",
                    sprintf "%s references %s" (package.GetName().Name) referenced.Name)
