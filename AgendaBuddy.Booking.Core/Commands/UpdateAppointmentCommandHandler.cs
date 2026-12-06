namespace AgendaBuddy.Booking.Core.Commands;

/// <summary>
/// The provider moving an appointment's times.
/// </summary>
/// <remarks>
/// <para>
/// Every decision is made against the STORED appointment, never the request body. The body names the participants,
/// and a guard that trusted them let anyone who put their own address in the body move any appointment whose
/// identifier they knew. Only the stored provider may move it: the calendar is theirs, and a customer asks through
/// the reschedule-request route instead.
/// </para>
/// <para>
/// The new window is held to the same rules a booking is: in the future, inside the provider's working hours, and
/// clear of their other appointments. Without them this route was a way to place a session anywhere the booking
/// route would refuse.
/// </para>
/// <para>
/// Status is server-owned and is not read from the body; it changes only through the status route.
/// </para>
/// </remarks>
public class UpdateAppointmentCommandHandler(
    IMediator mediator,
    IProviderService providerService,
    IBookingService bookingService,
    IEventStore eventStore,
    IDateTimeProvider dateTimeProvider) : IRequestHandler<UpdateAppointmentCommand, Result<AppointmentEntity>>
{
    public async Task<Result<AppointmentEntity>> Handle(UpdateAppointmentCommand request, CancellationToken cancellationToken)
    {
        GuardClause.ArgumentIsNotNull(request, nameof(request));

        var requested = request.AppointmentEntity;
        await mediator.Publish(new UpdateAppointmentEvent { AppointmentEntity = requested }, cancellationToken);

        var outcome = await SearchAndUpdateAppointment(requested, request.RequestedByEmail);
        if (outcome.IsSuccess)
        {
            await eventStore.SaveAsync(new Event
            {
                Id = ObjectId.GenerateNewId(),
                TimeStamp = DateTime.UtcNow,
                Status = "Success",
                Type = "UpdateAppointmentCommand",
                Data = JsonSerializer.Serialize(outcome.Value)
            });
            return outcome;
        }

        await eventStore.SaveAsync(new Event
        {
            Id = ObjectId.GenerateNewId(),
            TimeStamp = DateTime.UtcNow,
            Status = "Failed",
            Type = "UpdateAppointmentCommand",
            Data = JsonSerializer.Serialize(requested)
        });
        return outcome;
    }

    private async Task<Result<AppointmentEntity>> SearchAndUpdateAppointment(
        AppointmentEntity requested, string requestedByEmail)
    {
        var identifier = requested.Identifier;
        var notUpdated = $"Error when trying to update appointment identifier: {identifier}";

        var stored = await bookingService.SearchAppointmentAsync(identifier);
        if (stored is null) return Result.Fail<AppointmentEntity>(notUpdated);

        if (!string.Equals(requestedByEmail, stored.EmailProvider, StringComparison.OrdinalIgnoreCase))
            return Result.Fail<AppointmentEntity>(
                "Only the provider can move a session directly. A customer requests a reschedule.");

        if (stored.AppointmentStatus is AppointmentStatus.Completed or AppointmentStatus.Cancelled)
            return Result.Fail<AppointmentEntity>("A completed or cancelled appointment cannot be moved.");

        var start = requested.Start;
        var end = requested.End;
        if (end <= start)
            return Result.Fail<AppointmentEntity>("An appointment must end after it starts.");
        if (start <= dateTimeProvider.UtcNow)
            return Result.Fail<AppointmentEntity>("Appointments must be moved to a future time.");

        var provider = await providerService.FindProvidersAsync(
            SupportTools<ProviderEntity>.FilterByEmail(stored.EmailProvider));
        if (provider is null) return Result.Fail<AppointmentEntity>(notUpdated);

        if (!AvailabilityCalculator.IsWithinWorkingHours(provider, start, end))
            return Result.Fail<AppointmentEntity>(
                $"{stored.EmailProvider} is not available then. Pick a time from their calendar.");

        // The provider's embedded list is the calendar the booking route's overlap query also describes; the
        // appointment being moved is excluded, so shifting a session by half an hour does not collide with itself.
        var overlaps = (provider.AppointmentEntities ?? []).Any(a =>
            a.Identifier != identifier
            && !a.DayOff
            && a.AppointmentStatus != AppointmentStatus.Cancelled
            && a.Start < end
            && a.End > start);
        if (overlaps)
            return Result.Fail<AppointmentEntity>(
                $"This time overlaps with an existing appointment for {stored.EmailProvider}.");

        var embedded = provider.AppointmentEntities?.FirstOrDefault(a => a.Identifier == identifier);
        if (embedded is null) return Result.Fail<AppointmentEntity>(notUpdated);

        stored.Start = start;
        stored.End = end;
        if (!await bookingService.UpdateAppointmentAsync(identifier, stored))
            return Result.Fail<AppointmentEntity>(notUpdated);

        embedded.Start = start;
        embedded.End = end;
        return await providerService.UpdateProviderAsync(provider.Id.ToString(), provider)
            ? Result.Ok(stored)
            : Result.Fail<AppointmentEntity>(notUpdated);
    }
}
