using AgendaBuddy.Library.Tools;

namespace AgendaBuddy.Booking.Tests.Commands;

// BookingService/ProviderService are concrete, non-virtual classes, so Moq cannot mock the
// business-logic path without a Library change. The GuardClause null-check below is the genuinely new,
// cheaply testable behavior; the Result<T> success/failure mapping is verified end-to-end by the real
// AgendaBuddy.IntegrationTests suite (Contract/Persistence/Audit against a real Mongo container).
[TestSubject(typeof(BookingAppointmentCommandHandler))]
public class BookingAppointmentCommandHandlerTest
{
    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new BookingAppointmentCommandHandler(
            Mock.Of<IMediator>(), null!, null!, Mock.Of<IEventStore>(), null!, null!,
            Mock.Of<IPaymentGateway>(), Mock.Of<INotificationDispatcher>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }

    private static AppointmentEntity Forged() => new()
    {
        Id = ObjectId.GenerateNewId(),
        Identifier = "victim-identifier",
        EmailProvider = "provider@example.com",
        EmailCustomer = "customer@example.com",
        Start = new DateTime(2030, 1, 7, 10, 0, 0, DateTimeKind.Utc),
        End = new DateTime(2030, 1, 7, 11, 0, 0, DateTimeKind.Utc),
        AppointmentStatus = AppointmentStatus.Completed,
        AppointmentDescription = "forged",
        DayOff = true,
        ServiceFee = 0.01m,
        ServiceFeeType = FeeType.Hourly,
        ServiceDurationMinutes = 600,
        PaymentAmountMinor = 1,
        PaymentCurrency = "xxx",
        PricingVersion = 99,
        ProposedStart = new DateTime(2030, 1, 8, 10, 0, 0, DateTimeKind.Utc),
        ProposedBy = "customer@example.com",
        PreviousStart = new DateTime(2030, 1, 6, 10, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public void ServerAuthoritative_KeepsOnlyWhoWhenAndWhichService()
    {
        var forged = Forged();
        forged.ServiceName = "Consultation";

        var stored = BookingAppointmentCommandHandler.ServerAuthoritative(forged);

        Assert.Equal(forged.EmailProvider, stored.EmailProvider);
        Assert.Equal(forged.EmailCustomer, stored.EmailCustomer);
        Assert.Equal(forged.Start, stored.Start);
        Assert.Equal(forged.End, stored.End);
        Assert.Equal("Consultation", stored.ServiceName);
    }

    [Fact]
    public void ServerAuthoritative_DiscardsStatusDayOffIdentityRescheduleStateAndPrice()
    {
        var forged = Forged();

        var stored = BookingAppointmentCommandHandler.ServerAuthoritative(forged);

        Assert.Equal(AppointmentStatus.Requested, stored.AppointmentStatus);
        Assert.Equal(
            EnumHelper<AppointmentStatus>.GetEnumDescription(AppointmentStatus.Requested),
            stored.AppointmentDescription);
        Assert.False(stored.DayOff);
        Assert.NotEqual(forged.Identifier, stored.Identifier);
        Assert.NotEqual(forged.Id, stored.Id);
        Assert.NotEqual(ObjectId.Empty, stored.Id);
        Assert.Null(stored.ServiceName);
        Assert.Null(stored.ServiceFee);
        Assert.Null(stored.ServiceFeeType);
        Assert.Null(stored.ServiceDurationMinutes);
        Assert.Null(stored.PaymentAmountMinor);
        Assert.Null(stored.PaymentCurrency);
        Assert.Null(stored.PricingVersion);
        Assert.Null(stored.ProposedStart);
        Assert.Null(stored.ProposedBy);
        Assert.Null(stored.PreviousStart);
    }
}
