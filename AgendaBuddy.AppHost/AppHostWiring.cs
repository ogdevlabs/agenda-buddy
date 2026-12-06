using AgendaBuddy.Library;

namespace AgendaBuddy.AppHost;

/// <summary>
/// Where the resource graph is being built for.
/// </summary>
internal enum DeploymentTarget
{
    /// <summary>
    /// Local development. MongoDB runs as a container the AppHost provisions itself.
    /// </summary>
    Local,

    /// <summary>
    /// Cloud publish. The data services are managed and arrive as connection strings, because a
    /// dev container on a persistent volume is not a production database.
    /// </summary>
    Cloud
}

/// <summary>
/// Builds the Agenda Buddy resource graph: the data services and the seven API services.
/// </summary>
/// <remarks>
/// Kept separate from <c>Program.cs</c> so the graph can be asserted without starting anything —
/// no container runtime is needed to check the wiring, only to run it.
/// </remarks>
internal static class AppHostWiring
{
    /// <summary>
    /// Adds every resource to <paramref name="builder"/>.
    /// </summary>
    /// <param name="builder">The distributed application builder to populate.</param>
    /// <param name="target">
    /// Which shape to build. Defaults to <see cref="DeploymentTarget.Cloud"/> when the AppHost is
    /// publishing and <see cref="DeploymentTarget.Local"/> when it is running. Passed explicitly by
    /// tests, so both shapes are assertable without a publish run.
    /// </param>
    /// <returns>The same builder, so callers can chain.</returns>
    internal static IDistributedApplicationBuilder Configure(
        IDistributedApplicationBuilder builder,
        DeploymentTarget? target = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var deployTarget = target
            ?? (builder.ExecutionContext.IsPublishMode ? DeploymentTarget.Cloud : DeploymentTarget.Local);

        // Signing keys as secret parameters: Aspire prompts once, stores them in user secrets, and
        // masks them in the dashboard. This is what lets AC-1.1 hold in a shell with no exported
        // environment variables, without committing an .env file. On publish, azd
        // prompts for the same parameters and keeps them in Key Vault.
        var jwtPublicKey = builder.AddParameter("jwt-public-key", secret: true);
        var jwtPrivateKey = builder.AddParameter("jwt-private-key", secret: true);

        // Declared in the Cloud shape only, deliberately. An unset secret parameter resolves to
        // ValueMissing, which parks every resource that references it in Waiting with nothing logged
        // (ISSUE-001) -- so requiring a mail-provider key locally would break the whole graph for
        // anyone who has not got one. Locally, email delivery is simply off and Identity warns at
        // startup naming the key.
        IResourceBuilder<ParameterResource>? resendApiKey = null;
        IResourceBuilder<ParameterResource>? stripeApiKey = null;
        IResourceBuilder<ParameterResource>? stripeWebhookSecret = null;
        IResourceBuilder<ParameterResource>? paymentsMode = null;

        // Push delivery. Declared in both shapes, but on different terms, and the difference is the whole
        // point.
        //
        // LOCALLY: only when a value actually exists in configuration. Push has to be testable against an
        // emulator, so it cannot be cloud-only like resendApiKey — but an unconditional AddParameter with no
        // user secret resolves to ValueMissing and parks every service that references it in Waiting with
        // nothing logged (ISSUE-001). Reading configuration first is what lets a machine with credentials get
        // push and a machine without get a working graph.
        //
        // IN THE CLOUD: unconditionally, exactly as resendApiKey is. ⚠️ The conditional CANNOT be used there,
        // and this was the bug: `builder.Configuration` is empty of these parameters while the AppHost is
        // being published, because azd supplies parameter values at provision time and not to the app model
        // during manifest generation. So the condition was always false in the Cloud shape, the parameters
        // never reached the generated Bicep, and the deployed services resolved UnconfiguredPushSender —
        // a deployed environment that could never push, with nothing anywhere reporting why.
        //
        // Either way, both are declared together: a project id with no credential cannot mint a token, and a
        // credential with no project id has no URL to send to. One alone is a service that looks configured
        // and fails at send time.
        IResourceBuilder<ParameterResource>? pushProjectId = null;
        IResourceBuilder<ParameterResource>? pushServiceAccountJson = null;

        var pushConfiguredLocally =
            !string.IsNullOrWhiteSpace(builder.Configuration["Parameters:push-firebase-project-id"])
            && !string.IsNullOrWhiteSpace(builder.Configuration["Parameters:push-service-account-json"]);

        if (deployTarget == DeploymentTarget.Cloud || pushConfiguredLocally)
        {
            pushProjectId = builder.AddParameter("push-firebase-project-id");
            pushServiceAccountJson = builder.AddParameter("push-service-account-json", secret: true);
        }

        // Two logical databases, matching what the services already expect: the six domain services
        // share agenda_buddy, Identity owns IdentityDb. The resource name is hyphenated because
        // ASPIRE006 rejects underscores; the second argument keeps the physical name.
        IResourceBuilder<IResourceWithConnectionString> agendaDb;
        IResourceBuilder<IResourceWithConnectionString> identityDb;

        // Only a resource the AppHost provisions itself can be waited on — a connection string to a
        // managed service has no lifecycle to observe, so E-6's gating is local-only.
        IResourceBuilder<IResource>? mongoToWaitFor = null;

        if (deployTarget == DeploymentTarget.Local)
        {
            // Persistent volume so seeded data survives a restart — which is exactly why the root
            // password has to be pinned. Aspire's default generates a fresh one on every run and
            // rewrites the user secret, while the volume keeps the root user created by the first
            // run. From the second run on, the container's credentials no longer match the ones in
            // the volume, the mongodb health check never reaches Healthy, and every service gated
            // by WaitFor(mongo) sits in Waiting forever with nothing logged (ISSUE-001). A declared
            // secret parameter is stable across runs and stays masked in the dashboard.
            var mongoPassword = builder.AddParameter("mongodb-password", secret: true);

            var mongo = builder.AddMongoDB("mongodb", password: mongoPassword)
                .WithDataVolume();

            agendaDb = mongo.AddDatabase("agenda-buddy", "agenda_buddy");
            identityDb = mongo.AddDatabase("IdentityDb");

            mongoToWaitFor = mongo;

            if (!string.IsNullOrWhiteSpace(builder.Configuration["Parameters:stripe-api-key"]))
            {
                stripeApiKey = builder.AddParameter("stripe-api-key", secret: true);
                if (!string.IsNullOrWhiteSpace(builder.Configuration["Parameters:stripe-webhook-secret"]))
                    stripeWebhookSecret = builder.AddParameter("stripe-webhook-secret", secret: true);
            }
        }
        else
        {
            // Azure Container Apps is the deployment target Aspire supports first-class: `azd up`
            // turns this graph into an ACA environment with one container app per service. Naming
            // the environment here rather than letting azd infer it keeps the generated
            // infrastructure stable across deployments.
            builder.AddAzureContainerAppEnvironment("agenda-buddy-env");

            // MongoDB is external and managed: its connection strings are supplied at deploy
            // time, so nothing about production storage is decided in this file. Names match the
            // local resources, so the environment variables the services receive are identical in
            // both shapes.
            agendaDb = builder.AddConnectionString("agenda-buddy");
            identityDb = builder.AddConnectionString("IdentityDb");

            // Without this a deployed environment has no email delivery, which means no working
            // password reset -- the token has nowhere to go.
            resendApiKey = builder.AddParameter("resend-api-key", secret: true);
            stripeApiKey = builder.AddParameter("stripe-api-key", secret: true);
            stripeWebhookSecret = builder.AddParameter("stripe-webhook-secret", secret: true);
            paymentsMode = builder.AddParameter("payments-mode");
        }
        // spendsBcrypt: Identity's login and register are the only routes in the system that hash a
        // password — 262 ms of CPU each, measured — so it is the only service the per-IP limiter applies
        // to (ARCHITECTURE.md D-4).
        var identity = AddApi<Projects.AgendaBuddy_Identity>(
            "identity", identityDb, needsPrivateKey: true, spendsBcrypt: true, needsEmailDelivery: true);
        if (deployTarget == DeploymentTarget.Local)
        {
            identity
                .WithEnvironment("Email__LocalCaptureEnabled", "true");
        }
        var booking = AddApi<Projects.AgendaBuddy_Booking_Api>(
            "booking", agendaDb, needsPushDelivery: true, needsPayments: true);
        var customer = AddApi<Projects.AgendaBuddy_Customer_Api>("customer", agendaDb, needsPushDelivery: true);
        // Provider emails the operator when a showcase is reported.
        var provider = AddApi<Projects.AgendaBuddy_Provider_Api>("provider", agendaDb, needsEmailDelivery: true);

        // Showcase images. Blob storage, never MongoDB: images are the one thing here that grows by megabytes
        // (ADR-069). Locally an Azurite emulator; in the cloud a storage account the provider reaches with its
        // managed identity, so no storage key exists to leak. Only Provider references it — every image is
        // served through its authenticated route, and there is no public blob URL.
        var storage = builder.AddAzureStorage("storage");
        if (deployTarget == DeploymentTarget.Local)
            storage.RunAsEmulator(emulator => emulator.WithDataVolume());
        var media = storage.AddBlobs("media");
        provider.WithReference(media);
        if (deployTarget == DeploymentTarget.Local)
            provider.WaitFor(storage);
        var calendar = AddApi<Projects.AgendaBuddy_Calendar_Api>("calendar", agendaDb);
        var services = AddApi<Projects.AgendaBuddy_Services_Api>("services", agendaDb);
        var profession = AddApi<Projects.AgendaBuddy_Profession_Api>("profession", agendaDb);

        // The eighth resource. launchProfileName: null for the same reason as the seven
        // services (AC-1.4) — Gateway has no appsettings.json/launchSettings.json of its own to adopt
        // an applicationUrl from.
        //
        // WithReference injects services__<name>__http__0 for each destination — the service-discovery
        // keys the routing config reads to resolve where to forward a request (Aspire's DCP orchestrator
        // fronts every WithReference-injected address with its own stable local proxy port, so it never
        // goes stale across a destination's restart). WaitFor on all seven means the gateway only reports
        // healthy once every destination it could route to is also healthy, mirroring how every service
        // above waits on mongodb before it is considered up.
        // Explicit, because Gateway has no appsettings.json for Aspire to derive one from (unlike
        // the seven services above) — without this, the resource has zero EndpointAnnotations at
        // all, so nothing is here for WithExternalHttpEndpoints() below to mark external, and the
        // Cloud publisher would deploy a Gateway with no ingress whatsoever, not merely internal.
        //
        // Locally the host port is PINNED (LocalGatewayAddress — see its remarks for why the Gateway is
        // exempt from AC-1.4 while the seven services are not). Only the host port is fixed; the port the
        // Gateway itself listens on stays Aspire-assigned, so this reserves one predictable address for
        // clients without reintroducing a hardcoded bind. In the Cloud shape the platform owns ingress,
        // so no port is pinned there.
        var gateway = builder.AddProject<Projects.AgendaBuddy_Gateway>("gateway", launchProfileName: null)
            .WithHttpEndpoint(
                name: "http",
                port: deployTarget == DeploymentTarget.Local ? LocalGatewayAddress.Port : null);

        foreach (var service in new[] { booking, calendar, customer, provider, services, profession, identity })
        {
            gateway.WithReference(service);
            gateway.WaitFor(service);
        }

        // The Gateway is MobileApp's only address (F-015) — it is the one process that needs
        // ingress. The seven domain services stay internal-only in the Cloud shape (see AddApi).
        if (deployTarget == DeploymentTarget.Cloud) gateway.WithExternalHttpEndpoints();

        // The same configuration-gated controls as the seven services (see AddApi). The Gateway is the one
        // process a browser or phone talks to directly, so it is where HSTS matters most.
        if (deployTarget == DeploymentTarget.Local)
        {
            gateway.WithEnvironment("Security__Local", "true");
        }
        else
        {
            gateway.WithEnvironment("Security__Hsts__Enabled", "true");
            gateway.WithEnvironment("Security__ForwardedHeaders__Enabled", "true");
        }

        // These URLs are handed to something outside the app — a QR printed for phone cameras, a calendar
        // subscription fetched by Apple's and Google's servers, Stripe's post-checkout redirect — and the Gateway is the only address either can
        // reach, so each is told the Gateway's own endpoint rather than deriving one from a request header. In the
        // cloud the endpoint's own URL carries its http scheme while the ingress serves TLS; the feed URL is a bearer
        // credential and a QR is long-lived, so all are stated as https rather than relying on the ingress redirect.
        var gatewayEndpoint = gateway.GetEndpoint("http");
        if (deployTarget == DeploymentTarget.Cloud)
        {
            var httpsGateway = ReferenceExpression.Create($"https://{gatewayEndpoint.Property(EndpointProperty.Host)}");
            calendar.WithEnvironment("CalendarFeed__BaseUrl", httpsGateway);
            provider.WithEnvironment("Showcase__Go__BaseUrl", httpsGateway);
            booking.WithEnvironment("Payments__PublicBaseUrl", httpsGateway);
        }
        else
        {
            calendar.WithEnvironment("CalendarFeed__BaseUrl", gatewayEndpoint);
            provider.WithEnvironment("Showcase__Go__BaseUrl", gatewayEndpoint);
            booking.WithEnvironment("Payments__PublicBaseUrl", gatewayEndpoint);
        }

        return builder;

        IResourceBuilder<ProjectResource> AddApi<TProject>(
            string name,
            IResourceBuilder<IResourceWithConnectionString> database,
            bool needsPrivateKey = false,
            bool spendsBcrypt = false,
            bool needsEmailDelivery = false,
            bool needsPushDelivery = false,
            bool needsPayments = false)
            where TProject : IProjectMetadata, new()
        {
            // launchProfileName: null keeps Aspire from adopting the launch profile's
            // applicationUrl, which pins localhost:603x — the very thing the AppHost exists to
            // get rid of (AC-1.4).
            //
            // WithReference alone injects ConnectionStrings__<resource name> — agenda-buddy or
            // IdentityDb — but MongoConnectionResolver's primary key is ConnectionStrings:mongodb,
            // which is what the services, their 28 resolution tests and the resolver's own error
            // message all name. So the reference is kept for the dashboard relationship and the
            // connection string is also injected under the canonical key, still pointing at the
            // service's own database.
            var service = builder.AddProject<TProject>(name, launchProfileName: null)
                .WithReference(database)
                .WithEnvironment("ConnectionStrings__mongodb", database)
                .WithEnvironment("JWT_PUBLIC_KEY", jwtPublicKey);

            // Two configuration-gated controls. Gating them on configuration rather than on
            // IsProduction() is not a preference: services run as PRODUCTION under this AppHost, because
            // AddProject is called with launchProfileName: null while launchSettings.json sets
            // DOTNET_ENVIRONMENT=Development for the AppHost process alone. An environment-gated HSTS
            // would therefore emit Strict-Transport-Security for localhost — which browsers cache
            // stickily and across projects — and an environment-gated limiter would throttle every local
            // run (ARCHITECTURE.md D-6).
            //
            // So the composition root states which it is, and the services stop guessing:
            if (deployTarget == DeploymentTarget.Local)
            {
                // Both controls stay off, and the service knows that is deliberate rather than a
                // forgotten deployment key, so it logs no startup warning (D-7).
                service.WithEnvironment("Security__Local", "true");
            }
            else
            {
                // The cloud graph turns them ON here, so shipping without them takes an
                // edit to this file rather than an omission somewhere else. HSTS everywhere; the limiter
                // only where BCrypt is spent.
                service.WithEnvironment("Security__Hsts__Enabled", "true");

                // Every request reaches a service through the ingress and the Gateway; without this the
                // limiter partitions on a proxy's address and HSTS never sees a TLS request.
                service.WithEnvironment("Security__ForwardedHeaders__Enabled", "true");

                if (spendsBcrypt) service.WithEnvironment("Security__RateLimiting__Enabled", "true");
            }

            // That alone is not enough. Aspire also adopts each service's Kestrel:Endpoints from
            // appsettings.json, which pins the same 603x/703x ports by another route. Those keys
            // are deliberately retained for standalone and Compose runs (E-12), so the port is
            // cleared here in the orchestration graph rather than deleted from the services.
            // Clearing TargetPort too, since for a project resource the process binds it directly.
            foreach (var endpoint in service.Resource.Annotations.OfType<EndpointAnnotation>())
            {
                endpoint.Port = null;
                endpoint.TargetPort = null;
            }

            // Only Identity signs tokens; the rest merely validate them, so only Identity needs
            // the private key.
            if (needsPrivateKey) service.WithEnvironment("JWT_PRIVATE_KEY", jwtPrivateKey);

            // Identity sends account email and Provider sends showcase reports to the operator. Null in the
            // Local shape, so nothing is injected and ResendEmailSender degrades to a logged no-op.
            if (needsEmailDelivery && resendApiKey is not null)
                service.WithEnvironment("Email__ApiKey", resendApiKey);

            if (needsPayments && stripeApiKey is not null)
                service.WithEnvironment("Payments__Stripe__ApiKey", stripeApiKey);
            if (needsPayments && stripeWebhookSecret is not null)
                service.WithEnvironment("Payments__Stripe__WebhookSecret", stripeWebhookSecret);
            if (needsPayments && paymentsMode is not null)
                service.WithEnvironment("Payments__Mode", paymentsMode);

            // Booking and Customer are the two services that PRODUCE notifications, so they are the two that
            // need to reach FCM. Null when no credentials are configured, so nothing is injected and
            // AddPushDelivery falls back to UnconfiguredPushSender.
            if (needsPushDelivery && pushProjectId is not null && pushServiceAccountJson is not null)
            {
                service.WithEnvironment("Push__FirebaseProjectId", pushProjectId);
                service.WithEnvironment("Push__ServiceAccountJson", pushServiceAccountJson);
            }

            if (mongoToWaitFor is not null) service.WaitFor(mongoToWaitFor);

            return service;
        }
    }
}
