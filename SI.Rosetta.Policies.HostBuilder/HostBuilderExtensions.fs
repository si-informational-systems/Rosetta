namespace SI.Rosetta.Policies.HostBuilder

open System
open System.Reflection
open System.Runtime.CompilerServices
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open SI.Rosetta.Persistence.KurrentDB
open SI.Rosetta.Policies
open SI.Rosetta.Policies.KurrentDB

/// Registered with the policies, so they're added only once
type internal PoliciesAdded() = class end

/// The registrations behind every Use…/Add… entry point: they only need the services and the configuration, so they
/// work with IHostBuilder, IHostApplicationBuilder (Host.CreateApplicationBuilder, WebApplication.CreateBuilder) or a
/// plain IServiceCollection
[<AutoOpen>]
module ServiceCollectionExtensions =
    /// A plain IServiceCollection may have no logging
    let private LoggerFactoryOf (sp: IServiceProvider) =
        match sp.GetService<ILoggerFactory>() with
        | null -> NullLoggerFactory.Instance :> ILoggerFactory
        | loggerFactory -> loggerFactory

    /// The policies registration names, reacting to eventRepository's streams
    let internal AddPoliciesTo (services: IServiceCollection) (configuration: IConfiguration) (registration: PoliciesRegistration)
                               (eventRepository: Type) =
        if services |> Seq.exists (fun descriptor -> descriptor.ServiceType = typeof<PoliciesAdded>) then
            raise (InvalidOperationException("Policies can only be added once: by `UsePolicies` or `AddPolicies`."))
        services.AddSingleton<PoliciesAdded>(PoliciesAdded()) |> ignore
        // Each has its [<ReactsTo>], and its own group of its stream
        PolicyTypes.CheckOneGroupEach registration.PolicyTypes

        // Transients, resolved in each event's scope, so a handler can take scoped and transient services: an Aggregate
        // Handler, which keeps the last command's PublishedEvents, is a fresh one for every event
        for handlerType in registration.HandlerTypes do
            services.AddTransient(handlerType) |> ignore
        // Every policy's status, for the "rosetta-policies" health check, and how a policy retries
        services.TryAddSingleton<PolicyStatuses>()
        services.TryAddSingleton<PolicyRetries>(PolicyRetries.Default)

        match eventRepository with
        | t when t = typeof<KurrentDB> ->
            // The application's clients, shared with Aggregates and Projections when they're in the same host
            KurrentDBServices.AddKurrentDBClients services configuration
            services.AddTransient<IPolicySubscriptionFactory>(fun sp ->
                KurrentDBPolicySubscriptionFactory(
                    LoggerFactoryOf sp,
                    sp.GetRequiredService<KurrentDB.Client.KurrentDBClient>(),
                    sp.GetRequiredService<KurrentDB.Client.KurrentDBPersistentSubscriptionsClient>(),
                    sp.GetServices<SI.Rosetta.Common.IEventUpcaster>()) :> IPolicySubscriptionFactory) |> ignore
        | _ -> raise (Exception("Only types extending `EventRepository` can be used as an Event Repository generic option!"))

        services.AddHostedService(fun sp ->
            new PoliciesHostedService(sp, registration, (LoggerFactoryOf sp).CreateLogger<PoliciesHostedService>())) |> ignore
        services

    /// The policies registration names, reacting to 'EventRepository's streams
    let internal AddNamedPolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (services: IServiceCollection) (configuration: IConfiguration) (registration: PoliciesRegistration) =
        AddPoliciesTo services configuration registration typeof<'EventRepository>

    /// The policies in policiesAssembly, reacting to 'EventRepository's streams, and every policy handler in it
    let AddPolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (services: IServiceCollection) (configuration: IConfiguration) (policiesAssembly: Assembly) =
        AddNamedPolicies<'EventRepository> services configuration (PoliciesRegistration.OfAssembly policiesAssembly)

[<AutoOpen>]
module HostBuilderExtensions =
    /// The policies in policiesAssembly, reacting to 'EventRepository's streams
    let UsePolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (hostBuilder: IHostBuilder) (policiesAssembly: Assembly) =
        hostBuilder.ConfigureServices(fun ctx services ->
            AddPolicies<'EventRepository> services ctx.Configuration policiesAssembly |> ignore)

// C#-friendly (tupled) extension method delegating to the F# function above
[<Extension>]
module CSharp_HostBuilderExtensions =
    [<Extension>]
    let UsePolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (hostBuilder: IHostBuilder, policiesAssembly: Assembly) =
        HostBuilderExtensions.UsePolicies<'EventRepository> hostBuilder policiesAssembly

/// Extension methods for IHostApplicationBuilder (Host.CreateApplicationBuilder, WebApplication.CreateBuilder) and
/// IServiceCollection, from C# or F#, delegating to the F# functions above. The ones that take an
/// Action<PoliciesRegistration> name the policies (policies.Policy<…>()) or the assemblies to find them in
/// (policies.FromAssemblyOf<…>()), on IHostBuilder too
[<Extension; AbstractClass; Sealed>]
type PoliciesExtensions =
    /// The policies in policiesAssembly, reacting to 'EventRepository's streams
    [<Extension>]
    static member UsePolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (builder: IHostApplicationBuilder, policiesAssembly: Assembly) =
        ServiceCollectionExtensions.AddPolicies<'EventRepository> builder.Services builder.Configuration policiesAssembly |> ignore
        builder

    /// The policies register names, reacting to 'EventRepository's streams
    [<Extension>]
    static member UsePolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (builder: IHostApplicationBuilder, register: Action<PoliciesRegistration>) =
        ServiceCollectionExtensions.AddNamedPolicies<'EventRepository>
            builder.Services builder.Configuration (PoliciesRegistration.Of register) |> ignore
        builder

    /// The policies register names, reacting to 'EventRepository's streams
    [<Extension>]
    static member UsePolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (hostBuilder: IHostBuilder, register: Action<PoliciesRegistration>) =
        // Named now, so a mistake fails here and not when the host is built
        let registration = PoliciesRegistration.Of register
        hostBuilder.ConfigureServices(fun ctx services ->
            ServiceCollectionExtensions.AddNamedPolicies<'EventRepository> services ctx.Configuration registration |> ignore)

    /// The policies in policiesAssembly, reacting to 'EventRepository's streams
    [<Extension>]
    static member AddPolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (services: IServiceCollection, configuration: IConfiguration, policiesAssembly: Assembly) =
        ServiceCollectionExtensions.AddPolicies<'EventRepository> services configuration policiesAssembly

    /// The policies register names, reacting to 'EventRepository's streams
    [<Extension>]
    static member AddPolicies<'EventRepository
        when 'EventRepository : not struct and 'EventRepository : (new : unit -> 'EventRepository)
        and 'EventRepository :> EventRepository>
        (services: IServiceCollection, configuration: IConfiguration, register: Action<PoliciesRegistration>) =
        ServiceCollectionExtensions.AddNamedPolicies<'EventRepository> services configuration (PoliciesRegistration.Of register)
