using AgendaBuddy.ServiceDefaults;
namespace AgendaBuddy.Booking.Api.Modules;

public class BookingModule : ICarterModule
{
    /// <summary>
    /// The public origin Stripe redirects back to after hosted payment setup — the Gateway, injected by the AppHost.
    /// Never the request's own <c>Host</c> outside a local run: behind the Gateway that is an internal address.
    /// </summary>
    public const string PaymentsBaseUrlKey = "Payments:PublicBaseUrl";

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var booking = app.MapGroup("api/v1/booking")
            .WithTags("BookingAPI")
            .WithOpenApi()
            .AddEndpointFilter<ProblemDetailsServiceEndpointFilter>();

        const string ProviderRole = "Provider";
        const string CustomerRole = "Customer";

        booking.MapPost("/appointments",
                async Task<Results<ValidationProblem, ForbidHttpResult, Created<DataResponse<AppointmentEntity>>, BadRequest<DataResponse<AppointmentEntity>>>> (
                    IMediator mediator,
                    ClaimsPrincipal user,
                    AppointmentEntity appointmentEntity,
                    IValidator<AppointmentEntity> appointmentValidator,
                    CancellationToken cancellationToken) =>
                {
                    // This is the one route swapped from MiniValidator.TryValidate to
                    // Validot for a real vertical-slice comparison. The other two original routes below (PUT,
                    // DELETE) are deliberately untouched.
                    var validationResult = appointmentValidator.Validate(appointmentEntity);
                    if (validationResult.AnyErrors)
                        return TypedResults.ValidationProblem(
                            validationResult.MessageMap.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()));

                    // A customer books for themselves, or a provider books a client onto their own calendar. The
                    // role has to match the side of the appointment the caller claims to be, or a provider could
                    // book as somebody's customer and a customer could fill a provider's calendar as its owner.
                    var bookingAsCustomer = OwnershipGuard.IsOwner(user, appointmentEntity.EmailCustomer)
                                            && user.IsInRole(CustomerRole);
                    var bookingAsProvider = OwnershipGuard.IsOwner(user, appointmentEntity.EmailProvider)
                                            && user.IsInRole(ProviderRole);
                    if (!bookingAsCustomer && !bookingAsProvider) return TypedResults.Forbid();

                    var result = await mediator.Send(new BookAppointmentCommand { AppointmentEntity = appointmentEntity },
                        cancellationToken);

                    if (result.IsSuccess)
                        return TypedResults.Created($"/api/v1/appointments/{result.Value.Identifier}",
                            DataResponse<AppointmentEntity>.Ok(result.Value));
                    return TypedResults.BadRequest(
                        DataResponse<AppointmentEntity>.Fail(result.Errors.Select(e => e.Message)));
                })
            .WithName("BookAppointment")
            .RequireAuthorization();

        booking.MapPut("/appointments/",
                async Task<Results<ValidationProblem, ForbidHttpResult, Accepted<DataResponse<AppointmentEntity>>, BadRequest<DataResponse<AppointmentEntity>>>> (
                    IMediator mediator,
                    ClaimsPrincipal user,
                    AppointmentEntity appointmentEntity,
                    BookingService bookingService,
                    CancellationToken cancellationToken) =>
                {
                    if (!MiniValidator.TryValidate(appointmentEntity, out var errors))
                        return TypedResults.ValidationProblem(errors);

                    // Authorised against the STORED appointment; the body's participant emails are not consulted.
                    // Only its provider may move it — a customer asks through reschedule-request. An unknown
                    // identifier answers exactly as a foreign one does.
                    var stored = await bookingService.SearchAppointmentAsync(appointmentEntity.Identifier);
                    if (stored is null || !OwnershipGuard.IsOwner(user, stored.EmailProvider))
                        return TypedResults.Forbid();

                    var result = await mediator.Send(
                        new UpdateAppointmentCommand
                        {
                            AppointmentEntity = appointmentEntity,
                            RequestedByEmail = stored.EmailProvider
                        },
                        cancellationToken);

                    if (result.IsSuccess)
                        return TypedResults.Accepted($"/api/v1/appointments/{appointmentEntity.Identifier}",
                            DataResponse<AppointmentEntity>.Ok(result.Value));
                    return TypedResults.BadRequest(
                        DataResponse<AppointmentEntity>.Fail(result.Errors.Select(e => e.Message)));
                })
            .WithName("UpdateAppointment")
            .RequireAuthorization();

        booking.MapDelete("/appointments/",
                async Task<Results<ValidationProblem, ForbidHttpResult, NoContent, BadRequest<DataResponse<AppointmentEntity>>>> (
                    IMediator mediator,
                    ClaimsPrincipal user,
                    [FromBody] AppointmentEntity appointmentEntity,
                    BookingService bookingService,
                    CancellationToken cancellationToken) =>
                {
                    if (!MiniValidator.TryValidate(appointmentEntity, out var errors))
                        return TypedResults.ValidationProblem(errors);

                    // Authorised against the STORED appointment. The body's participant emails are ignored: a
                    // caller who named themselves there could otherwise cancel anybody's appointment by
                    // identifier. An unknown identifier answers exactly as a foreign one does.
                    if (!IsParticipant(user, await bookingService.SearchAppointmentAsync(appointmentEntity.Identifier)))
                        return TypedResults.Forbid();

                    // From the TOKEN, never the body. It selects the rule that applies — a customer must give
                    // 24 hours' notice, a provider may cancel at any notice — so a caller who could name it could
                    // cancel late by claiming to be the provider.
                    var cancelledBy = OwnershipGuard.ResolveCallerEmail(user);
                    if (cancelledBy is null) return TypedResults.Forbid();

                    var result = await mediator.Send(
                        new CancelAppointmentCommand
                        {
                            Identifier = appointmentEntity.Identifier,
                            CancelledByEmail = cancelledBy
                        },
                        cancellationToken);

                    // A 204 cannot carry a body by HTTP semantics, so the success Value is discarded here rather
                    // than forced into an envelope -- a disclosed exception to Requirement 10's blanket claim, not
                    // a silent one. See CancelAppointmentCommandHandler's remarks and T11's final verification.
                    if (result.IsSuccess) return TypedResults.NoContent();
                    return TypedResults.BadRequest(
                        DataResponse<AppointmentEntity>.Fail(result.Errors.Select(e => e.Message)));
                })
            .WithName("CancelAppointment")
            .RequireAuthorization();

        // ── Appointment status, session notes, payments ───────────────────────────────────────────
        //
        // Every route here is authenticated, ownership-guarded, and role-checked
        // where a role distinction exists — five routes in this solution once returned PII to anonymous
        // callers, and the fix was a guard on every route.

        // Status is SERVER-OWNED: the PUT above ignores the field, and this is
        // the only way to change it. The transition runs through AppointmentEntity.TransitionTo, so Book() and
        // Complete() — dead code until now — hold the rules.

        booking.MapGet("/payments/account",
                async (ClaimsPrincipal user, PaymentAccountService paymentAccounts) =>
                {
                    var email = OwnershipGuard.ResolveCallerEmail(user);
                    if (email is null) return Results.Forbid();

                    var status = await paymentAccounts.GetStatusAsync(email, user.IsInRole(ProviderRole));
                    return status is null ? Results.NotFound() : Results.Ok(status);
                })
            .WithName("GetPaymentAccountStatus")
            .RequireAuthorization();

        booking.MapPost("/payments/customer/setup",
            async (ClaimsPrincipal user, HttpRequest request, PaymentAccountService paymentAccounts,
                IConfiguration configuration, IHostEnvironment environment) =>
                {
                    try { OwnershipGuard.AssertRole(user, CustomerRole); }
                    catch (ForbiddenException) { return Results.Forbid(); }

                    var email = OwnershipGuard.ResolveCallerEmail(user);
                    if (email is null) return Results.Forbid();

                    var publicOrigin = PublicBaseUrl.Resolve(configuration, environment, request, PaymentsBaseUrlKey);
                    if (publicOrigin is null)
                    {
                        return Results.Problem(
                            detail: "Payment setup is not configured on this server.",
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "payment_setup_unavailable");
                    }
                    var successUrl = $"{publicOrigin}/api/v1/payments/customer/return"
                        + "?session_id={CHECKOUT_SESSION_ID}";
                    var cancelUrl = $"{publicOrigin}/api/v1/payments/customer/cancel";
                    try
                    {
                        var link = await paymentAccounts.BeginCustomerSetupAsync(email, successUrl, cancelUrl);
                        return link is null ? Results.NotFound() : Results.Ok(link);
                    }
                    catch (PaymentGatewayUnavailableException)
                    {
                        return Results.Problem(
                            detail: "Stripe payment setup is not configured.",
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "payment_setup_unavailable");
                    }
                })
            .WithName("BeginCustomerPaymentSetup")
            .RequireAuthorization();

        booking.MapPost("/payments/customer/setup/complete",
                async (ClaimsPrincipal user, CompletePaymentSetupRequest request,
                    PaymentAccountService paymentAccounts) =>
                {
                    try { OwnershipGuard.AssertRole(user, CustomerRole); }
                    catch (ForbiddenException) { return Results.Forbid(); }

                    var email = OwnershipGuard.ResolveCallerEmail(user);
                    if (email is null || string.IsNullOrWhiteSpace(request.SessionId)) return Results.BadRequest();
                    var status = await paymentAccounts.CompleteCustomerSetupAsync(email, request.SessionId);
                    return status is null ? Results.NotFound() : Results.Ok(status);
                })
            .WithName("CompleteCustomerPaymentSetup")
            .RequireAuthorization();

        booking.MapPost("/payments/provider/onboarding",
            async (ClaimsPrincipal user, HttpRequest request, PaymentAccountService paymentAccounts,
                IConfiguration configuration, IHostEnvironment environment) =>
                {
                    try { OwnershipGuard.AssertRole(user, ProviderRole); }
                    catch (ForbiddenException) { return Results.Forbid(); }

                    var email = OwnershipGuard.ResolveCallerEmail(user);
                    if (email is null) return Results.Forbid();

                    var publicOrigin = PublicBaseUrl.Resolve(configuration, environment, request, PaymentsBaseUrlKey);
                    if (publicOrigin is null)
                    {
                        return Results.Problem(
                            detail: "Payment setup is not configured on this server.",
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "payment_setup_unavailable");
                    }
                    var returnUrl = $"{publicOrigin}/api/v1/payments/provider/return";
                    var refreshUrl = $"{publicOrigin}/api/v1/payments/provider/refresh";
                    try
                    {
                        var link = await paymentAccounts.BeginProviderOnboardingAsync(email, returnUrl, refreshUrl);
                        return link is null ? Results.NotFound() : Results.Ok(link);
                    }
                    catch (PaymentGatewayUnavailableException)
                    {
                        return Results.Problem(
                            detail: "Stripe payout setup is not configured.",
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "payment_setup_unavailable");
                    }
                })
            .WithName("BeginProviderPayoutOnboarding")
            .RequireAuthorization();

        booking.MapPost("/appointments/{identifier}/status",
                async Task<Results<Ok<DataResponse<AppointmentStatusResponse>>, ForbidHttpResult, NotFound, Conflict<string>, BadRequest<string>>> (
                    string identifier,
                    ClaimsPrincipal user,
                    AppointmentStatusRequest request,
                    BookingService bookingService,
                    IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    // Enum.TryParse also accepts the NUMERIC form, and — less obviously — accepts undefined numbers:
                    // TryParse<AppointmentStatus>("99") succeeds with the value 99. Enum.IsDefined is what turns that
                    // into a 400 rather than letting it reach the transition and answer 409, which would imply the state
                    // exists and merely conflicts.
                    if (request is null
                        || !Enum.TryParse<AppointmentStatus>(request.Status, ignoreCase: true, out var target)
                        || !Enum.IsDefined(target))
                    {
                        return TypedResults.BadRequest("status must be one of: Booked, Completed.");
                    }

                    // A third party gets the same 404 as an unknown identifier, so this route cannot be used to
                    // learn which appointments exist.
                    var appointment = await bookingService.SearchAppointmentAsync(identifier);
                    if (!IsParticipant(user, appointment)) return TypedResults.NotFound();

                    // Only the PROVIDER may move an appointment out of Requested. Booking is the provider
                    // accepting the request, and completing is a claim about work delivered — neither is
                    // something the requesting customer can assert about the other party. A customer could
                    // previously promote their own request straight to Booked, which made "Booked" mean
                    // nothing: it no longer distinguished an accepted session from a pending one.
                    if (!OwnershipGuard.IsOwner(user, appointment!.EmailProvider)) return TypedResults.Forbid();

                    try
                    {
                        var result = await mediator.Send(
                            new ChangeAppointmentStatusCommand { Identifier = identifier, TargetStatus = target },
                            cancellationToken);

                        if (result.IsFailed) return TypedResults.Conflict(result.Errors[0].Message);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // The entity's own guard refused the transition. 409 rather than 400: the request is
                        // well-formed, it conflicts with the current state.
                        return TypedResults.Conflict(ex.Message);
                    }

                    return TypedResults.Ok(DataResponse<AppointmentStatusResponse>.Ok(
                        new AppointmentStatusResponse(identifier, target.ToString())));
                })
            .WithName("ChangeAppointmentStatus")
            .RequireAuthorization();

        // ── Reschedule ───────────────────────────────────────────────────────────────────────────────
        //
        // Three routes, and the asymmetry between them IS the product decision: the calendar is the
        // PROVIDER'S, so they move a session outright; a CUSTOMER asks and the provider answers. A
        // customer able to move a session on somebody else's calendar unilaterally is not a reschedule
        // feature, it is a booking overwrite.
        //
        // None of them accepts participant emails, and none accepts an end time. Both parties come from
        // the stored appointment, and the session's length is carried across — so neither who is involved
        // nor how long the session is can be asserted by a caller on a move.

        // The provider moving a booked session. Nothing here that PUT /appointments/ could not already do
        // to the times; what it adds is that the move is no longer SILENT — the customer is notified and
        // the previous time is recorded.
        booking.MapPost("/appointments/{identifier}/reschedule",
                async Task<Results<Ok<DataResponse<AppointmentEntity>>, ForbidHttpResult, NotFound, Conflict<string>, BadRequest<string>>> (
                    string identifier,
                    ClaimsPrincipal user,
                    RescheduleRequest request,
                    BookingService bookingService,
                    IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    if (request is null || request.NewStartUtc == default)
                        return TypedResults.BadRequest("newStartUtc is required.");

                    // A third party gets the same 404 as an unknown identifier; then the provider specifically.
                    var appointment = await bookingService.SearchAppointmentAsync(identifier);
                    if (!IsParticipant(user, appointment)) return TypedResults.NotFound();
                    if (!OwnershipGuard.IsOwner(user, appointment!.EmailProvider)) return TypedResults.Forbid();

                    var result = await mediator.Send(
                        new RescheduleAppointmentCommand
                        {
                            Identifier = identifier,
                            NewStartUtc = request.NewStartUtc,
                            RequestedByEmail = appointment.EmailProvider
                        },
                        cancellationToken);

                    // 409, not 400: the request is well-formed and conflicts with the appointment's state —
                    // already completed, cancelled, or moved to a time that is now in the past.
                    if (result.IsFailed)
                        return TypedResults.Conflict(string.Join(" ", result.Errors.Select(e => e.Message)));

                    return TypedResults.Ok(DataResponse<AppointmentEntity>.Ok(result.Value));
                })
            .WithName("RescheduleAppointment")
            .RequireAuthorization();

        // The customer asking. The appointment does NOT move — the proposal is recorded alongside it, so
        // every calendar keeps showing the session where it still is until the provider answers.
        booking.MapPost("/appointments/{identifier}/reschedule-request",
                async Task<Results<Ok<DataResponse<AppointmentEntity>>, ForbidHttpResult, NotFound, Conflict<string>, BadRequest<string>>> (
                    string identifier,
                    ClaimsPrincipal user,
                    RescheduleRequest request,
                    BookingService bookingService,
                    IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    if (request is null || request.NewStartUtc == default)
                        return TypedResults.BadRequest("newStartUtc is required.");

                    var appointment = await bookingService.SearchAppointmentAsync(identifier);
                    if (!IsParticipant(user, appointment)) return TypedResults.NotFound();

                    // Whoever is asking is taken from the token, not the body: it decides who owes the
                    // answer, and a caller who could name it could make the other party's request for them.
                    var requestedBy = OwnershipGuard.ResolveCallerEmail(user);
                    if (requestedBy is null) return TypedResults.Forbid();

                    var result = await mediator.Send(
                        new RequestRescheduleCommand
                        {
                            Identifier = identifier,
                            ProposedStartUtc = request.NewStartUtc,
                            RequestedByEmail = requestedBy
                        },
                        cancellationToken);

                    if (result.IsFailed)
                        return TypedResults.Conflict(string.Join(" ", result.Errors.Select(e => e.Message)));

                    return TypedResults.Ok(DataResponse<AppointmentEntity>.Ok(result.Value));
                })
            .WithName("RequestAppointmentReschedule")
            .RequireAuthorization();

        // Answering. Either party may hold an outstanding proposal, so this is not provider-only — but the
        // handler refuses an answer from whoever made the proposal, or asking and agreeing would be one act.
        booking.MapPost("/appointments/{identifier}/reschedule-answer",
                async Task<Results<Ok<DataResponse<AppointmentEntity>>, ForbidHttpResult, NotFound, Conflict<string>, BadRequest<string>>> (
                    string identifier,
                    ClaimsPrincipal user,
                    AnswerRescheduleRequest request,
                    BookingService bookingService,
                    IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    if (request is null) return TypedResults.BadRequest("approve is required.");

                    var appointment = await bookingService.SearchAppointmentAsync(identifier);
                    if (!IsParticipant(user, appointment)) return TypedResults.NotFound();

                    var answeredBy = OwnershipGuard.ResolveCallerEmail(user);
                    if (answeredBy is null) return TypedResults.Forbid();

                    var result = await mediator.Send(
                        new AnswerRescheduleCommand
                        {
                            Identifier = identifier,
                            Approve = request.Approve,
                            AnsweredByEmail = answeredBy
                        },
                        cancellationToken);

                    if (result.IsFailed)
                        return TypedResults.Conflict(string.Join(" ", result.Errors.Select(e => e.Message)));

                    return TypedResults.Ok(DataResponse<AppointmentEntity>.Ok(result.Value));
                })
            .WithName("AnswerAppointmentReschedule")
            .RequireAuthorization();

        // ── Session notes — the most sensitive data in the product ───────────────────────────────────────────
        //
        // The owning provider is taken from the CALLER'S TOKEN and never from the request. NoteService
        // asks for a providerEmail, and a route that passed a client-supplied one through would hand any
        // authenticated caller every provider's notes for any appointment identifier they can guess — identifiers a
        // customer already receives in their own appointment responses.
        //
        // KeyNotFoundException and UnauthorizedAccessException BOTH map to 403, so a caller cannot
        // tell "someone else's note" from "no such note". For a therapist, the existence of a note is itself
        // disclosure.
        booking.MapGet("/appointments/{identifier}/notes",
                async Task<Results<Ok<DataResponse<IEnumerable<NoteEntity>>>, ForbidHttpResult>> (
                    string identifier, ClaimsPrincipal user, BookingService bookingService,
                    IMediator mediator, CancellationToken cancellationToken) =>
                {
                    var providerEmail = user.FindFirstValue(ClaimTypes.NameIdentifier);

                    try
                    {
                        OwnershipGuard.AssertRole(user, ProviderRole);

                        var appointment = await bookingService.SearchAppointmentAsync(identifier);
                        // A missing appointment answers 403 alongside a foreign one: distinguishing them would turn
                        // this route into an appointment-existence oracle for any authenticated provider.
                        OwnershipGuard.AssertOwner(user, appointment?.EmailProvider);
                    }
                    catch (ForbiddenException) { return TypedResults.Forbid(); }

                    var result = await mediator.Send(
                        new GetAppointmentNotesQuery { ProviderEmail = providerEmail!, Identifier = identifier },
                        cancellationToken);
                    return TypedResults.Ok(DataResponse<IEnumerable<NoteEntity>>.Ok(result.Value));
                })
            .WithName("GetAppointmentNotes")
            .RequireAuthorization();

        booking.MapPost("/appointments/{identifier}/notes",
                async Task<Results<Created<DataResponse<NoteEntity>>, ForbidHttpResult, BadRequest<string>>> (
                    string identifier, ClaimsPrincipal user, NoteRequest request,
                    BookingService bookingService, IMediator mediator, IValidator<NoteRequest> noteValidator,
                    CancellationToken cancellationToken) =>
                {
                    // Party Review: replaces the inline IsNullOrWhiteSpace check with NoteSpec, wired here
                    // for the first time (authored, unwired, since T02). Same failure branch shape (BadRequest<string>).
                    if (noteValidator.Validate(request).AnyErrors)
                        return TypedResults.BadRequest("content is required.");

                    var providerEmail = user.FindFirstValue(ClaimTypes.NameIdentifier);

                    try
                    {
                        OwnershipGuard.AssertRole(user, ProviderRole);
                        var appointment = await bookingService.SearchAppointmentAsync(identifier);
                        OwnershipGuard.AssertOwner(user, appointment?.EmailProvider);
                    }
                    catch (ForbiddenException) { return TypedResults.Forbid(); }

                    // providerEmail from the token, appointmentIdentifier from the path. A body carrying either is
                    // ignored — NoteRequest has no such field, which is the cheapest way to guarantee it.
                    var result = await mediator.Send(
                        new CreateAppointmentNoteCommand
                        {
                            ProviderEmail = providerEmail!,
                            Identifier = identifier,
                            Content = request.Content
                        },
                        cancellationToken);

                    return TypedResults.Created($"/api/v1/booking/notes/{result.Value.Id}", DataResponse<NoteEntity>.Ok(result.Value));
                })
            .WithName("CreateAppointmentNote")
            .RequireAuthorization();

        booking.MapPut("/notes/{id}",
                async Task<Results<Ok<DataResponse<NoteEntity>>, ForbidHttpResult, BadRequest<string>>> (
                    string id, ClaimsPrincipal user, NoteRequest request,
                    IMediator mediator, IValidator<NoteRequest> noteValidator, CancellationToken cancellationToken) =>
                {
                    if (noteValidator.Validate(request).AnyErrors)
                        return TypedResults.BadRequest("content is required.");

                    var providerEmail = user.FindFirstValue(ClaimTypes.NameIdentifier);

                    try
                    {
                        OwnershipGuard.AssertRole(user, ProviderRole);
                        if (providerEmail is null) throw new ForbiddenException();

                        var result = await mediator.Send(
                            new UpdateAppointmentNoteCommand { Id = id, ProviderEmail = providerEmail, Content = request.Content },
                            cancellationToken);
                        return TypedResults.Ok(DataResponse<NoteEntity>.Ok(result.Value));
                    }
                    // Both causes answer the same way, deliberately.
                    catch (ForbiddenException) { return TypedResults.Forbid(); }
                    catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
                    catch (KeyNotFoundException) { return TypedResults.Forbid(); }
                })
            .WithName("UpdateAppointmentNote")
            .RequireAuthorization();

        booking.MapDelete("/notes/{id}",
                async Task<Results<NoContent, ForbidHttpResult>> (
                    string id, ClaimsPrincipal user, IMediator mediator, CancellationToken cancellationToken) =>
                {
                    var providerEmail = user.FindFirstValue(ClaimTypes.NameIdentifier);

                    try
                    {
                        OwnershipGuard.AssertRole(user, ProviderRole);
                        if (providerEmail is null) throw new ForbiddenException();

                        await mediator.Send(
                            new DeleteAppointmentNoteCommand { Id = id, ProviderEmail = providerEmail }, cancellationToken);
                        // A 204 cannot carry a body by HTTP semantics -- same disclosed exception to
                        // Requirement 10's blanket claim as AgendaBuddy.Booking.Api's Cancel route.
                        return TypedResults.NoContent();
                    }
                    catch (ForbiddenException) { return TypedResults.Forbid(); }
                    catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
                    catch (KeyNotFoundException) { return TypedResults.Forbid(); }
                })
            .WithName("DeleteAppointmentNote")
            .RequireAuthorization();

        booking.MapGet("/appointments/{identifier}/payment",
                async Task<Results<Ok<DataResponse<PaymentEntity>>, ForbidHttpResult, NotFound>> (
                    string identifier, ClaimsPrincipal user,
                    BookingService bookingService, IMediator mediator, CancellationToken cancellationToken) =>
                {
                    var appointment = await bookingService.SearchAppointmentAsync(identifier);
                    if (!IsParticipant(user, appointment)) return TypedResults.NotFound();

                    // A third party was already answered 404 above, the same as an unknown identifier.
                    var result = await mediator.Send(new GetAppointmentPaymentQuery { Identifier = identifier }, cancellationToken);
                    return result.IsFailed ? TypedResults.NotFound() : TypedResults.Ok(DataResponse<PaymentEntity>.Ok(result.Value));
                })
            .WithName("GetAppointmentPayment")
            .RequireAuthorization();
    }

    private static bool IsParticipant(ClaimsPrincipal user, AppointmentEntity? appointment) =>
        appointment is not null
        && (OwnershipGuard.IsOwner(user, appointment.EmailProvider)
            || OwnershipGuard.IsOwner(user, appointment.EmailCustomer));
}
