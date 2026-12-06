using Microsoft.Extensions.Caching.Distributed;

namespace AgendaBuddy.Customer.Api.Modules;

public class CustomerModule : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var customers = app.MapGroup("/api/v1/customers")
            .WithTags("CustomerAPI")
            .WithOpenApi()
            .AddEndpointFilter<ProblemDetailsServiceEndpointFilter>();

        // Create a Customer, verifying for duplicate record.
        customers.MapPost("/", async Task<Results<ValidationProblem, ForbidHttpResult, Created<DataResponse<CustomerEntity>>>> (
            IMediator mediator,
            ClaimsPrincipal user,
            CustomerEntity customerEntity,
            CancellationToken cancellationToken) =>
        {
            if (!MiniValidator.TryValidate(customerEntity, out var errors))
                return TypedResults.ValidationProblem(errors);

            // Both arms, as on Provider's POST. Without the ownership check any signed-in caller could create the
            // profile under somebody else's address before they did, and learn from the duplicate refusal whether
            // an address already had one. Without the role check a provider could hold a customer profile too.
            // AgendaBuddyExceptionHandler maps ForbiddenException to 403 centrally.
            OwnershipGuard.AssertRole(user, "Customer");
            OwnershipGuard.AssertOwner(user, customerEntity.Email);

            // The duplicate-email check lives in AddCustomerCommandHandler, so
            // this route is endpoint/DI wiring only.
            var result = await mediator.Send(new AddCustomerCommand { CustomerEntity = customerEntity }, cancellationToken);

            if (result.IsSuccess)
                return TypedResults.Created($"/api/v1/customers/{result.Value.Id}", DataResponse<CustomerEntity>.Ok(result.Value));

            return TypedResults.ValidationProblem(GenerateErrorMessage(
                "Customer Registration Error", result.Errors.Select(e => e.Message).ToArray()));
        })
        .WithName("CreateCustomer")
        .RequireAuthorization();

        customers.MapPut("/{email}",
            async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, Accepted<DataResponse<CustomerEntity>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                CustomerEntity customerEntity,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                if (!MiniValidator.TryValidate(customerEntity, out var errors))
                    return TypedResults.ValidationProblem(errors);

                // Deliberately NOT wrapped in try/catch. This is the route that demonstrates the central
                // mapping: AgendaBuddyExceptionHandler turns ForbiddenException into 403 whether or not an
                // endpoint remembered to catch it. ForbidHttpResult stays in the union above on purpose: this
                // route still returns 403, so removing it would drop 403 from the generated OpenAPI while the
                // behaviour was unchanged.
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(new UpdateCustomerCommand { Email = email, CustomerEntity = customerEntity }, cancellationToken);

                if (result.IsSuccess)
                {
                    // agenda-buddy-xrw: same gap as Provider's PUT -- the 5-minute cache-aside TTL on
                    // GET /{email} was never invalidated on write.
                    await cache.RemoveAsync($"customers-{Emails.Normalize(email)}", cancellationToken);
                    return TypedResults.Accepted("api/v1/customers", DataResponse<CustomerEntity>.Ok(result.Value));
                }

                return TypedResults.NotFound();
            })
            .WithName("UpdateCustomer")
            .RequireAuthorization();

        customers.MapGet("",
            async Task<Ok<DataResponse<PagedResponse<CustomerContact>>>> (
                IMediator mediator,
                ClaimsPrincipal user,
                CancellationToken cancellationToken,
                int? page = null, int? pageSize = null) =>
            {
                // ADR-026: the Provider role, not merely a token. The role alone is not the boundary -- it is
                // self-assignable at registration -- so the handler also scopes the page to the caller's own
                // subscribers and appointment counterparties and projects each to CustomerContact.
                //
                // No local try/catch: AgendaBuddyExceptionHandler maps ForbiddenException to 403 centrally.
                OwnershipGuard.AssertRole(user, "Provider");
                var providerEmail = OwnershipGuard.ResolveCallerEmail(user) ?? throw new ForbiddenException();

                // ADR-023. See Provider/Program.cs for why clamping rather than rejecting.
                var pageRequest = PageRequest.Clamp(page, pageSize);

                // Not cached: the page is per-provider and changes the moment a customer subscribes, and a shared
                // key is exactly how one caller's view gets served to another.
                var result = await mediator.Send(
                    new GetCustomersQuery { Page = pageRequest, ProviderEmail = providerEmail }, cancellationToken);

                // 204 is RETIRED (ADR-023): a client always gets a parseable body.
                return TypedResults.Ok(DataResponse<PagedResponse<CustomerContact>>.Ok(result.IsSuccess
                    ? result.Value
                    : PagedResponse<CustomerContact>.From([], 0, pageRequest)));
            })
            .WithName("GetAllCustomers")
            .RequireAuthorization();

        customers.MapGet("/{email}", async Task<Results<Ok<DataResponse<CustomerEntity>>, Ok<DataResponse<CustomerContact>>, NotFound>> (
            IMediator mediator,
            ClaimsPrincipal user,
            string email,
            IDistributedCache cache,
            CancellationToken cancellationToken) =>
        {
            // The cache holds the stored entity, never a response shape: which shape a caller gets is decided
            // below, per request, so one principal's view cannot be served to another from the cache.
            var key = $"customers-{Emails.Normalize(email)}";

            var customer = await cache.GetOrCreateAsync(key, async token =>
            {
                var result = await mediator.Send(new GetCustomerByEmailQuery { Email = email }, token);
                return result.IsSuccess ? result.Value : null!;
            }, cancellationToken: cancellationToken);

            if (customer is null)
                return TypedResults.NotFound();

            if (OwnershipGuard.IsOwner(user, customer.Email))
                return TypedResults.Ok(DataResponse<CustomerEntity>.Ok(customer));

            // Anyone else gets a contact projection if they are a provider this customer is related to, and
            // otherwise the same 404 as a missing customer -- a 403 would confirm the address has a profile.
            var callerEmail = OwnershipGuard.ResolveCallerEmail(user);
            if (callerEmail is null || !user.IsInRole("Provider"))
                return TypedResults.NotFound();

            var contact = await mediator.Send(
                new GetCustomerContactQuery { Customer = customer, ProviderEmail = callerEmail }, cancellationToken);

            return contact.IsSuccess
                ? TypedResults.Ok(DataResponse<CustomerContact>.Ok(contact.Value))
                : TypedResults.NotFound();
        })
            .WithName("GetCustomerByEmail")
            .RequireAuthorization();

        // ── provider subscriptions ────────────────────────────────────────────────────────────────────
        //
        // A customer can only manage their own subscriptions -- OwnershipGuard.AssertOwner on {email} the
        // same way UpdateCustomer already does. Subscribe/unsubscribe are idempotent by construction
        // ($addToSet/$pull in CustomerService), so a repeat call is a success, not a conflict.

        customers.MapPost("/{email}/subscriptions/{providerEmail}",
            async Task<Results<ForbidHttpResult, NotFound, Accepted<DataResponse<CustomerEntity>>>> (
                string email,
                string providerEmail,
                ClaimsPrincipal user,
                IMediator mediator,
                CancellationToken cancellationToken) =>
            {
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(
                    new SubscribeToProviderCommand { CustomerEmail = email, ProviderEmail = providerEmail }, cancellationToken);

                if (result.IsSuccess)
                    return TypedResults.Accepted("api/v1/customers", DataResponse<CustomerEntity>.Ok(result.Value));

                return TypedResults.NotFound();
            })
            .WithName("SubscribeToProvider")
            .RequireAuthorization();

        customers.MapDelete("/{email}/subscriptions/{providerEmail}",
            async Task<Results<ForbidHttpResult, NotFound, Accepted<DataResponse<CustomerEntity>>>> (
                string email,
                string providerEmail,
                ClaimsPrincipal user,
                IMediator mediator,
                CancellationToken cancellationToken) =>
            {
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(
                    new UnsubscribeFromProviderCommand { CustomerEmail = email, ProviderEmail = providerEmail }, cancellationToken);

                if (result.IsSuccess)
                    return TypedResults.Accepted("api/v1/customers", DataResponse<CustomerEntity>.Ok(result.Value));

                return TypedResults.NotFound();
            })
            .WithName("UnsubscribeFromProvider")
            .RequireAuthorization();

        customers.MapGet("/{email}/subscriptions",
            async Task<Results<ForbidHttpResult, NotFound, Ok<DataResponse<List<string>>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                CancellationToken cancellationToken) =>
            {
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(new GetSubscribedProvidersQuery { CustomerEmail = email }, cancellationToken);

                if (result.IsSuccess)
                    return TypedResults.Ok(DataResponse<List<string>>.Ok(result.Value));

                return TypedResults.NotFound();
            })
            .WithName("GetSubscribedProviders")
            .RequireAuthorization();

        // ── profile settings and erasure ──────────────────────────────────────────────────────────────
        //
        // Avatar and consent get DEDICATED routes rather than two more fields on PUT /{email}, which replaces
        // the whole document -- the same reason Provider's work-hours route is its own. Each is a targeted $set.

        customers.MapPut("/{email}/avatar",
            async Task<Results<ValidationProblem, ForbidHttpResult, NotFound, BadRequest<DataResponse<CustomerEntity>>, Ok<DataResponse<CustomerEntity>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                AvatarRequest request,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                if (!MiniValidator.TryValidate(request, out var errors))
                    return TypedResults.ValidationProblem(errors);

                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(
                    new SetCustomerAvatarCommand { Email = email, AvatarId = request.AvatarId }, cancellationToken);

                if (result.IsSuccess)
                {
                    await cache.RemoveAsync($"customers-{Emails.Normalize(email)}", cancellationToken);
                    return TypedResults.Ok(DataResponse<CustomerEntity>.Ok(result.Value));
                }

                // An id the catalogue does not know is the caller's mistake, not a missing account -- and the two
                // are worth telling apart, because a 404 would send a client looking for a profile that is there.
                return AvatarCatalog.IsKnown(request.AvatarId)
                    ? TypedResults.NotFound()
                    : TypedResults.BadRequest(DataResponse<CustomerEntity>.Fail(
                        result.Errors.Select(error => error.Message).ToArray()));
            })
            .WithName("SetCustomerAvatar")
            .RequireAuthorization();

        customers.MapPut("/{email}/consent",
            async Task<Results<ForbidHttpResult, NotFound, Ok<DataResponse<CustomerEntity>>>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                ConsentRequest request,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(
                    new SetCustomerConsentCommand
                    {
                        Email = email,
                        AcceptedTerms = request.AcceptedTerms,
                        AcceptedPrivacy = request.AcceptedPrivacy
                    },
                    cancellationToken);

                if (!result.IsSuccess)
                    return TypedResults.NotFound();

                await cache.RemoveAsync($"customers-{Emails.Normalize(email)}", cancellationToken);
                return TypedResults.Ok(DataResponse<CustomerEntity>.Ok(result.Value));
            })
            .WithName("SetCustomerConsent")
            .RequireAuthorization();

        // Account erasure. 204 whether or not a profile existed -- an account whose profile creation failed is
        // the one that most needs deleting, and a 404 here would make it permanently undeletable (App Review
        // Guideline 5.1.1(v)). The credential is deleted separately by DELETE /api/v1/auth/account, which the
        // client calls SECOND: this route authorises off that credential.
        customers.MapDelete("/{email}",
            async Task<Results<ForbidHttpResult, ProblemHttpResult, NoContent>> (
                string email,
                ClaimsPrincipal user,
                IMediator mediator,
                IDistributedCache cache,
                CancellationToken cancellationToken) =>
            {
                OwnershipGuard.AssertOwner(user, email);

                var result = await mediator.Send(
                    new DeleteCustomerAccountCommand { Email = email }, cancellationToken);

                if (!result.IsSuccess)
                {
                    return TypedResults.Problem(
                        detail: "Could not delete the account. Nothing has been removed; try again.",
                        statusCode: StatusCodes.Status500InternalServerError,
                        title: "account_deletion_failed");
                }

                // The cached read outlives the document by up to five minutes otherwise, so a client that
                // re-read its own profile straight after deleting it would be served the deleted copy.
                await cache.RemoveAsync($"customers-{Emails.Normalize(email)}", cancellationToken);
                return TypedResults.NoContent();
            })
            .WithName("DeleteCustomerAccount")
            .RequireAuthorization();
    }

    private static Dictionary<string, string[]> GenerateErrorMessage(string key, string[] values) =>
        new() { { key, values } };
}
