namespace AgendaBuddy.Booking.Domain.Commands;

[ExcludeFromCodeCoverage]
public class UpdateAppointmentCommand : IRequest<Result<AppointmentEntity>>
{
    public required AppointmentEntity AppointmentEntity { get; set; }

    /// <summary>
    /// The caller, from the token. Only the stored appointment's provider may move it, so the handler compares
    /// this against the stored record and never against the request body's participant emails.
    /// </summary>
    public required string RequestedByEmail { get; set; }
}
