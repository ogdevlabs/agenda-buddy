namespace AgendaBuddy.Provider.Api.Modules;

public class ProviderModule : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var providers = app.MapGroup("/api/v1/providers")
            .WithTags("ProviderAPI")
            .WithOpenApi()
            .AddEndpointFilter<ProblemDetailsServiceEndpointFilter>();

        // Create a Provider, verifying for duplicate record
        // create a Topic for the provider
        providers.MapPost("/", async Task<Results<ValidationProblem, Created<DataResponse<ProviderEntity>>>> (
                IMediator mediator,
                ClaimsPrincipal user,
                ProviderEntity providerEntity,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                if (!MiniValidator.TryValidate(providerEntity, out var errors))
                    return TypedResults.ValidationProblem(errors);

                // BOTH arms are required. A role check alone still lets one Provider create a
                // record under another provider's email, which is account takeover by registration. An ownership
                // check alone would let a Customer create provider records for themselves.
                //
                // This is one of only two AssertRole call sites in the solution -- per 13-security.md:137, the
                // `role` claim otherwise authorizes nothing at all.
                //
                // No local try/catch: AgendaBuddyExceptionHandler maps ForbiddenException to 403 centrally.
                OwnershipGuard.AssertRole(user, "Provider");
                OwnershipGuard.AssertOwner(user, providerEntity.Email);

                // Dispatched through mediator.Send with the request's CancellationToken. The duplicate-name
                // check lives in AddProviderCommandHandler, so this route is endpoint/DI wiring only.
                var result = await mediator.Send(new AddProviderCommand { ProviderEntity = providerEntity }, cancellationToken);

                if (result.IsSuccess)
                {
                    // GetAllProviders below caches by page/pageSize (key "providers-p{page}-s{size}"), and
                    // a new provider changes that list's content. The mobile client only ever requests
                    // page=1/size=25 (ProviderRouteBuilder.Providers' own defaults, which PageRequest.Clamp
                    // passes through unchanged) -- the one key actually served, not a general invalidate-all.
                    // A newly-registered provider was invisible to the directory for up to the 5-minute TTL
                    // without this.
                    // Both variants of the page the mobile client actually requests -- the filtered one is
                    // what the directory reads, the unfiltered one is the route's default.
                    await cache.RemoveAsync("providers-p1-s25-bTrue", cancellationToken);
                    await cache.RemoveAsync("providers-p1-s25-bFalse", cancellationToken);
                    return TypedResults.Created($"/api/v1/providers/{result.Value.Id}", DataResponse<ProviderEntity>.Ok(result.Value));
                }

                return TypedResults.ValidationProblem(GenerateErrorMessage(
                    "Provider Registration Error", result.Errors.Select(e => e.Message).ToArray()));
            })
            .WithName("CreateProvider")
            .RequireAuthorization();

        // Get provider list
        providers.MapGet("", async Task<Ok<DataResponse<PagedResponse<ProviderSummary>>>> (
            IMediator mediator,
            ClaimsPrincipal user,
            IShowcaseService showcaseService,
            CancellationToken cancellationToken,
            int? page = null, int? pageSize = null, bool bookableOnly = false) =>
        {
            // ADR-023. Clamped, never rejected: a 400 would tell an attacker the exact boundary and
            // leave an honest client no way to discover the cap. MaxPageSize is a SECURITY control -- an uncapped
            // page size would restore a full-dataset dump.
            var pageRequest = PageRequest.Clamp(page, pageSize);

            // Professions and services are embedded in ProviderEntity but written by separate API processes.
            // Their in-memory caches cannot invalidate this process, so caching the directory made successful
            // writes invisible to customers for five minutes.
            // A provider a customer has hidden leaves their directory. Excluded in the query, not after it, so the
            // page size and total stay honest.
            var callerEmail = OwnershipGuard.ResolveCallerEmail(user);
            var excluded = callerEmail is null || user.IsInRole("Provider")
                ? []
                : (await showcaseService.GetBlockedProviderIdsAsync(callerEmail)).ToList();

            var result = await mediator.Send(
                new GetProvidersQuery { Page = pageRequest, BookableOnly = bookableOnly, ExcludedProviderIds = excluded },
                cancellationToken);
            var providerCollection = result.IsSuccess ? result.Value : null;

            if (providerCollection is null)
            {
                // 204 is RETIRED (ADR-023): a client always gets a parseable body.
                return TypedResults.Ok(DataResponse<PagedResponse<ProviderSummary>>.Ok(
                    PagedResponse<ProviderSummary>.From([], 0, pageRequest)));
            }

            // ProviderEntity embeds AppointmentEntities (each carrying email_customer) and
            // SubscribedCustomerCollection, so authentication alone does not fix this: an authenticated
            // CUSTOMER browsing for a coach would still receive every provider's appointment book and client
            // roster.
            //
            // ⚠️ THE LIST IS HOMOGENEOUS -- every element is a ProviderSummary, including the caller's own record.
            // An owner loses nothing: GET /api/v1/providers/{email} returns their full record, and that route
            // DOES apply the ownership branch. Deviation recorded in api-contracts.md.
            var entries = await showcaseService.GetDirectoryEntriesAsync(providerCollection.Items.Select(p => p.Id));
            return TypedResults.Ok(DataResponse<PagedResponse<ProviderSummary>>.Ok(PagedResponse<ProviderSummary>.From(
                providerCollection.Items
                    .Select(p => ProviderSummary.From(p, entries.GetValueOrDefault(p.Id)))
                    .ToList(),
                providerCollection.TotalCount,
                pageRequest)));
        })
            // PII-bearing read, so no longer anonymous. Breaking change with zero reachable consumers.
            .WithName("GetAllProviders")
            .RequireAuthorization();

        // Get provider by Email
        providers.MapGet("/{email}", async Task<Results<Ok<DataResponse<ProviderEntity>>, Ok<DataResponse<ProviderSummary>>, NotFound>> (
            IMediator mediator,
            ClaimsPrincipal user,
            string email,
            IDistributedCache cache,
            CancellationToken cancellationToken) =>
        {
            var key = $"providers-{Emails.Normalize(email)}";

            var providerEntity = await cache.GetOrCreateAsync(key, async token =>
            {
                var result = await mediator.Send(new GetProviderByEmailQuery { Email = email }, token);
                return result.IsSuccess ? result.Value : null!;
            }, cancellationToken: cancellationToken);

            if (providerEntity is null)
                return TypedResults.NotFound();

            // Two shapes, selected by ownership. Deliberately NOT 403 for a provider you do not own -- reading
            // another provider's SUMMARY is a supported discovery flow. Only the embedded data is withheld.
            //
            // ⚠️ AssertOwner's null-claim fall-through used to land on the OWNER side, so a token carrying no
            // `sub` would have received the unprojected entity. Pinned by ProviderProjectionTest.T001_*.
            // IsOwner rather than catching AssertOwner's ForbiddenException: "not the owner" selects a narrower
            // shape here, it is not a failure, and exception-driven control flow on a read path is both slower and
            // misleading. Both share one implementation, so the null-claim rule cannot drift between them.
            return OwnershipGuard.IsOwner(user, providerEntity.Email)
                ? TypedResults.Ok(DataResponse<ProviderEntity>.Ok(providerEntity))
                : TypedResults.Ok(DataResponse<ProviderSummary>.Ok(ProviderSummary.From(providerEntity)));
        })
            // PII-bearing read, so no longer anonymous. Breaking change with zero reachable consumers.
            .WithName("GetProviderByEmail")
            .RequireAuthorization();

        // Update a provider, using email for search of the record
        providers.MapPut("/{email}", async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, Accepted<DataResponse<ProviderEntity>>>> (
            string email,
            ClaimsPrincipal user,
            IMediator mediator,
            ProviderEntity providerEntity,
            IDistributedCache cache,
            CancellationToken cancellationToken) =>
        {
            if (!MiniValidator.TryValidate(providerEntity, out var errors))
                return TypedResults.ValidationProblem(errors);

            try { OwnershipGuard.AssertOwner(user, email); }
            catch (ForbiddenException) { return TypedResults.Forbid(); }

            var result = await mediator.Send(new UpdateProviderCommand { Email = email, ProviderEntity = providerEntity }, cancellationToken);

            if (result.IsSuccess)
            {
                // agenda-buddy-xrw: the 5-minute cache-aside TTL on GET /{email} was never invalidated
                // on write, so a provider saving their own profile (EditProfileViewModel.SaveAsync)
                // couldn't see the change reflected back for up to 5 minutes.
                await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
                return TypedResults.Accepted("api/v1/providers", DataResponse<ProviderEntity>.Ok(result.Value));
            }

            return TypedResults.NotFound();
        })
        .WithName("UpdateProvider")
        .RequireAuthorization();

        // The provider's own working-day bounds — the window AvailabilityCalculator generates bookable slots
        // in. A dedicated route rather than a field on PUT /{email}: that route replaces the whole document,
        // so saving hours through it would carry every unrelated defect of a whole-document write with it.
        // This one is a targeted $set.
        providers.MapPut("/{email}/work-hours", async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, Ok<DataResponse<ProviderEntity>>>> (
            string email,
            ClaimsPrincipal user,
            IMediator mediator,
            WorkHoursRequest request,
            IDistributedCache cache,
            CancellationToken cancellationToken) =>
        {
            if (!MiniValidator.TryValidate(request, out var errors))
                return TypedResults.ValidationProblem(errors);

            try { OwnershipGuard.AssertOwner(user, email); }
            catch (ForbiddenException) { return TypedResults.Forbid(); }

            var result = await mediator.Send(
                new SetProviderWorkHoursCommand
                {
                    Email = email,
                    StartHour = request.StartHour,
                    EndHour = request.EndHour
                },
                cancellationToken);

            if (!result.IsSuccess)
                return TypedResults.NotFound();

            // Same reason as the PUT above: the cache-aside read of GET /{email} is not invalidated on
            // write, so without this the provider would not see their own new hours for up to 5 minutes.
            await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
            return TypedResults.Ok(DataResponse<ProviderEntity>.Ok(result.Value));
        })
        .WithName("SetProviderWorkHours")
        .RequireAuthorization();

        // Per-weekday hours. A DEDICATED route for the same reason the single-pair sibling above is one:
        // PUT /{email} replaces the whole document, so saving a calendar through it would carry every defect
        // of a whole-document write. Both routes coexist on purpose -- the single pair remains the fallback for
        // any weekday this one does not mention, so a provider who has never opened the new screen keeps
        // exactly the hours they had.
        providers.MapPut("/{email}/work-week", async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, BadRequest<DataResponse<ProviderEntity>>, Ok<DataResponse<ProviderEntity>>>> (
            string email,
            ClaimsPrincipal user,
            IMediator mediator,
            WorkWeekRequest request,
            IDistributedCache cache,
            CancellationToken cancellationToken) =>
        {
            // MiniValidator runs the per-day IValidatableObject too, so an unusable window or an unrecognised
            // weekday name is a 400 naming the day rather than a silent rewrite of the wrong one.
            if (!MiniValidator.TryValidate(request, out var errors))
                return TypedResults.ValidationProblem(errors);

            try { OwnershipGuard.AssertOwner(user, email); }
            catch (ForbiddenException) { return TypedResults.Forbid(); }

            var result = await mediator.Send(
                new SetProviderWorkWeekCommand
                {
                    Email = email,
                    Days = [.. request.Days.Select(day => new WorkDayHours(
                        day.ParsedDay!.Value, day.StartHour, day.EndHour, day.IsClosed))]
                },
                cancellationToken);

            if (!result.IsSuccess)
            {
                // A missing provider is a 404; anything else the handler refused is a 400 carrying its reason,
                // because the reasons here are specific and actionable (which day, and why).
                return result.Errors.Any(error => error.Message.Contains("No provider found"))
                    ? TypedResults.NotFound()
                    : TypedResults.BadRequest(
                        DataResponse<ProviderEntity>.Fail(result.Errors.Select(error => error.Message)));
            }

            // The cache-aside read of GET /{email} is not invalidated on write, so without this the provider
            // would not see their own new week for up to 5 minutes.
            await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
            return TypedResults.Ok(DataResponse<ProviderEntity>.Ok(result.Value));
        })
        .WithName("SetProviderWorkWeek")
        .RequireAuthorization();

        // ── Reporting and deactivation ────────────────────────────────────────────────────────────────

        // A provider's own metrics. {email} is in the path for symmetry with the other provider routes, NOT as a
        // selector — it must equal the caller's own claim, so there is nothing to enumerate.
        //
        // ⚠️ The report carries NO revenue figure, deliberately. The old formula was completed
        // appointments × the whole service catalogue's fees, and it cannot be corrected by arithmetic because an
        // appointment does not record which service it was booked for. `revenueAvailable: false` plus a reason,
        // rather than a plausible number that would be believed.
        //
        // Deliberately NOT wrapped in DataResponse<T>, unlike every other route in this file. This route calls
        // IReportingService directly rather than going through MediatR/Result<T>, and
        // ReportAndDeactivationTest deserialises the body at the root (ReadFromJsonAsync<ProviderReport>, and
        // a root-level "revenueAvailable"/"revenueUnavailableReason"). Wrapping it would be a real behaviour
        // change. See AgendaBuddy.Provider.Domain.Responses.DataResponse's own remarks.
        providers.MapGet("/{email}/report",
                async Task<Results<Ok<ProviderReport>, ForbidHttpResult, NotFound>> (
                    string email, ClaimsPrincipal user, IReportingService reporting) =>
                {
                    try
                    {
                        OwnershipGuard.AssertRole(user, "Provider");
                        OwnershipGuard.AssertOwner(user, email);

                        return TypedResults.Ok(await reporting.GetProviderReportAsync(email));
                    }
                    catch (ForbiddenException) { return TypedResults.Forbid(); }
                    // Safe: the caller has already proven the path email is their own claim, so this can only mean
                    // their own provider record is missing.
                    catch (KeyNotFoundException) { return TypedResults.NotFound(); }
                })
            .WithName("GetProviderReport")
            .RequireAuthorization();

        // A provider deactivates THEMSELVES. Role plus ownership, and no administrative bypass —
        // because there is no administrative role in this product (Identity's allow-list is exactly
        // {Provider, Customer}), so there is nobody else who could legitimately call this. An unguarded
        // version would let anyone take a business offline.
        providers.MapPost("/{email}/deactivate",
                async Task<Results<Accepted<DataResponse<ProviderEntity>>, ForbidHttpResult, NotFound>> (
                    string email,
                    ClaimsPrincipal user,
                    IMediator mediator,
                    IProviderService providerService,
                    IDistributedCache cache,
                    CancellationToken cancellationToken) =>
                {
                    try
                    {
                        OwnershipGuard.AssertRole(user, "Provider");
                        OwnershipGuard.AssertOwner(user, email);
                    }
                    catch (ForbiddenException) { return TypedResults.Forbid(); }

                    var existing = await providerService.FindProvidersAsync(
                        SupportTools<ProviderEntity>.FilterByEmail(email));
                    if (existing is null) return TypedResults.NotFound();

                    var result = await mediator.Send(new DeactivateProviderCommand { ProviderEntity = existing }, cancellationToken);

                    if (!result.IsSuccess)
                        return TypedResults.NotFound();

                    await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
                    return TypedResults.Accepted($"/api/v1/providers/{email}", DataResponse<ProviderEntity>.Ok(result.Value));
                })
            .WithName("DeactivateProvider")
            .RequireAuthorization();

        // ── profile settings and erasure ──────────────────────────────────────────────────────────────
        //
        // Avatar and consent get DEDICATED routes for the same reason work-hours above does: PUT /{email}
        // replaces the whole document, and here that also resets every nested ServiceEntity.Id to
        // ObjectId.Empty (agenda-buddy-2wf). Each of these is a targeted $set.

        providers.MapPut("/{email}/avatar",
            async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, BadRequest<DataResponse<ProviderEntity>>, Ok<DataResponse<ProviderEntity>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                AvatarRequest request,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                if (!MiniValidator.TryValidate(request, out var errors))
                    return TypedResults.ValidationProblem(errors);

                try { OwnershipGuard.AssertOwner(user, email); }
                catch (ForbiddenException) { return TypedResults.Forbid(); }

                var result = await mediator.Send(
                    new SetProviderAvatarCommand { Email = email, AvatarId = request.AvatarId }, cancellationToken);

                if (result.IsSuccess)
                {
                    await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
                    return TypedResults.Ok(DataResponse<ProviderEntity>.Ok(result.Value));
                }

                // An id the catalogue does not know is the caller's mistake, not a missing account -- and the two
                // are worth telling apart, because a 404 would send a client looking for a profile that is there.
                return AvatarCatalog.IsKnown(request.AvatarId)
                    ? TypedResults.NotFound()
                    : TypedResults.BadRequest(DataResponse<ProviderEntity>.Fail(
                        result.Errors.Select(error => error.Message).ToArray()));
            })
            .WithName("SetProviderAvatar")
            .RequireAuthorization();

        providers.MapPut("/{email}/consent",
            async Task<Results<ForbidHttpResult, NotFound, Ok<DataResponse<ProviderEntity>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                ConsentRequest request,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                try { OwnershipGuard.AssertOwner(user, email); }
                catch (ForbiddenException) { return TypedResults.Forbid(); }

                var result = await mediator.Send(
                    new SetProviderConsentCommand
                    {
                        Email = email,
                        AcceptedTerms = request.AcceptedTerms,
                        AcceptedPrivacy = request.AcceptedPrivacy
                    },
                    cancellationToken);

                if (!result.IsSuccess)
                    return TypedResults.NotFound();

                await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
                return TypedResults.Ok(DataResponse<ProviderEntity>.Ok(result.Value));
            })
            .WithName("SetProviderConsent")
            .RequireAuthorization();

        // Account erasure -- NOT the same operation as /deactivate above, which sets IsActive=false and keeps
        // everything. 204 whether or not a profile existed: an account whose profile creation failed is the one
        // that most needs deleting, and a 404 here would make it permanently undeletable (App Review Guideline
        // 5.1.1(v)). The credential is deleted separately by DELETE /api/v1/auth/account, which the client calls
        // SECOND, because this route authorises off that credential.
        providers.MapDelete("/{email}",
            async Task<Results<ForbidHttpResult, ProblemHttpResult, NoContent>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                try { OwnershipGuard.AssertOwner(user, email); }
                catch (ForbiddenException) { return TypedResults.Forbid(); }

                var result = await mediator.Send(
                    new DeleteProviderAccountCommand { Email = email }, cancellationToken);

                if (!result.IsSuccess)
                {
                    return TypedResults.Problem(
                        detail: "Could not delete the account. Nothing has been removed; try again.",
                        statusCode: StatusCodes.Status500InternalServerError,
                        title: "account_deletion_failed");
                }

                // The cached read outlives the document by up to five minutes otherwise, so a client that
                // re-read its own profile straight after deleting it would be served the deleted copy.
                await cache.RemoveAsync($"providers-{Emails.Normalize(email)}", cancellationToken);
                return TypedResults.NoContent();
            })
            .WithName("DeleteProviderAccount")
            .RequireAuthorization();
    }

    private static Dictionary<string, string[]> GenerateErrorMessage(string key, string[] values) =>
        new() { { key, values } };
}
