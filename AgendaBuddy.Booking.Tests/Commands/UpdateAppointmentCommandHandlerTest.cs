using AgendaBuddy.Library.Tools;

namespace AgendaBuddy.Booking.Tests.Commands;

public class UpdateAppointmentCommandHandlerTest
{
    private const string Provider = "provider@example.com";
    private const string Customer = "customer@example.com";
    private const string Identifier = "abc123";

    private static readonly DateTime Now = new(2030, 1, 7, 6, 0, 0, DateTimeKind.Utc); // a Monday

    private static DateTime At(int hour) => Now.Date.AddHours(hour);

    private static AppointmentEntity Stored(AppointmentStatus status = AppointmentStatus.Requested) => new()
    {
        Identifier = Identifier,
        EmailProvider = Provider,
        EmailCustomer = Customer,
        Start = At(10),
        End = At(11),
        AppointmentStatus = status
    };

    private static AppointmentEntity Requested(DateTime start, DateTime end) => new()
    {
        Identifier = Identifier,
        // Body participants are deliberately someone else's: the handler must never read them.
        EmailProvider = "stranger@example.com",
        EmailCustomer = "stranger@example.com",
        Start = start,
        End = end,
        // A forged status the caller must never see echoed back (agenda-buddy-2hd).
        AppointmentStatus = AppointmentStatus.Completed
    };

    private sealed class Rig
    {
        public Mock<IProviderService> Providers { get; } = new();
        public Mock<IBookingService> Bookings { get; } = new();
        public Mock<IEventStore> EventStore { get; } = new();
        public ProviderEntity Provider { get; }

        public Rig(AppointmentEntity stored, params AppointmentEntity[] others)
        {
            Provider = new ProviderEntity
            {
                Id = ObjectId.GenerateNewId(),
                Email = UpdateAppointmentCommandHandlerTest.Provider,
                AppointmentEntities =
                [
                    new AppointmentEntity
                    {
                        Identifier = stored.Identifier, EmailProvider = stored.EmailProvider,
                        EmailCustomer = stored.EmailCustomer, Start = stored.Start, End = stored.End,
                        AppointmentStatus = stored.AppointmentStatus
                    },
                    .. others
                ]
            };
            Bookings.Setup(b => b.SearchAppointmentAsync(Identifier)).ReturnsAsync(stored);
            Bookings.Setup(b => b.UpdateAppointmentAsync(Identifier, It.IsAny<AppointmentEntity>())).ReturnsAsync(true);
            Providers.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync(Provider);
            Providers.Setup(p => p.UpdateProviderAsync(Provider.Id.ToString(), Provider)).ReturnsAsync(true);
        }

        public UpdateAppointmentCommandHandler Handler()
        {
            var clock = new Mock<IDateTimeProvider>();
            clock.Setup(c => c.UtcNow).Returns(Now);
            return new UpdateAppointmentCommandHandler(
                Mock.Of<IMediator>(), Providers.Object, Bookings.Object, EventStore.Object, clock.Object);
        }
    }

    private static UpdateAppointmentCommand Command(AppointmentEntity requested, string by = Provider) =>
        new() { AppointmentEntity = requested, RequestedByEmail = by };

    [Fact]
    public async Task TheStoredProviderMovesTheSession_AndTheResponseIsThePersistedEntity()
    {
        var rig = new Rig(Stored());

        var result = await rig.Handler().Handle(Command(Requested(At(13), At(14))), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(AppointmentStatus.Requested, result.Value.AppointmentStatus);
        Assert.Equal(Provider, result.Value.EmailProvider);
        Assert.Equal(At(13), result.Value.Start);
        rig.Bookings.Verify(b => b.UpdateAppointmentAsync(Identifier,
            It.Is<AppointmentEntity>(a => a.EmailProvider == Provider && a.EmailCustomer == Customer
                                          && a.AppointmentStatus == AppointmentStatus.Requested)), Times.Once);
        rig.EventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Success")), Times.Once);
    }

    [Theory]
    [InlineData(Customer)]
    [InlineData("stranger@example.com")]
    public async Task AnyoneButTheStoredProviderIsRefused_AndNothingIsWritten(string caller)
    {
        var rig = new Rig(Stored());

        var result = await rig.Handler().Handle(Command(Requested(At(13), At(14)), caller), CancellationToken.None);

        Assert.True(result.IsFailed);
        rig.Bookings.Verify(b => b.UpdateAppointmentAsync(It.IsAny<string>(), It.IsAny<AppointmentEntity>()), Times.Never);
        rig.EventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed")), Times.Once);
    }

    [Fact]
    public async Task AMoveOutsideWorkingHoursIsRefused()
    {
        var rig = new Rig(Stored());

        var result = await rig.Handler().Handle(Command(Requested(At(3), At(4))), CancellationToken.None);

        Assert.True(result.IsFailed);
        rig.Bookings.Verify(b => b.UpdateAppointmentAsync(It.IsAny<string>(), It.IsAny<AppointmentEntity>()), Times.Never);
    }

    [Fact]
    public async Task AMoveOntoAnotherAppointmentIsRefused()
    {
        var other = new AppointmentEntity
        {
            Identifier = "other",
            EmailProvider = Provider,
            EmailCustomer = "c2@example.com",
            Start = At(13),
            End = At(14),
            AppointmentStatus = AppointmentStatus.Booked
        };
        var rig = new Rig(Stored(), other);

        var result = await rig.Handler().Handle(Command(Requested(At(13), At(14))), CancellationToken.None);

        Assert.True(result.IsFailed);
        Assert.Contains("overlaps", result.Errors[0].Message);
    }

    [Fact]
    public async Task ACancelledAppointmentDoesNotBlockTheMove_AndTheSessionDoesNotCollideWithItself()
    {
        var cancelled = new AppointmentEntity
        {
            Identifier = "other",
            EmailProvider = Provider,
            EmailCustomer = "c2@example.com",
            Start = At(13),
            End = At(14),
            AppointmentStatus = AppointmentStatus.Cancelled
        };
        var rig = new Rig(Stored(), cancelled);

        var result = await rig.Handler().Handle(Command(Requested(At(10).AddMinutes(30), At(13).AddMinutes(30))),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task AMoveIntoThePastIsRefused()
    {
        var rig = new Rig(Stored());

        var result = await rig.Handler().Handle(
            Command(Requested(Now.AddDays(-1).Date.AddHours(10), Now.AddDays(-1).Date.AddHours(11))),
            CancellationToken.None);

        Assert.True(result.IsFailed);
    }

    [Theory]
    [InlineData(AppointmentStatus.Completed)]
    [InlineData(AppointmentStatus.Cancelled)]
    public async Task AFinishedAppointmentCannotBeMoved(AppointmentStatus status)
    {
        var rig = new Rig(Stored(status));

        var result = await rig.Handler().Handle(Command(Requested(At(13), At(14))), CancellationToken.None);

        Assert.True(result.IsFailed);
    }

    [Fact]
    public async Task NoSuchAppointment_ReturnsFail_AndWritesAFailedAuditEvent()
    {
        var bookings = new Mock<IBookingService>();
        bookings.Setup(b => b.SearchAppointmentAsync(Identifier)).ReturnsAsync((AppointmentEntity)null!);
        var eventStore = new Mock<IEventStore>();
        var handler = new UpdateAppointmentCommandHandler(
            Mock.Of<IMediator>(), Mock.Of<IProviderService>(), bookings.Object, eventStore.Object,
            Mock.Of<IDateTimeProvider>());

        var result = await handler.Handle(Command(Requested(At(13), At(14))), CancellationToken.None);

        Assert.True(result.IsFailed);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed")), Times.Once);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new UpdateAppointmentCommandHandler(
            Mock.Of<IMediator>(), Mock.Of<IProviderService>(), Mock.Of<IBookingService>(), Mock.Of<IEventStore>(),
            Mock.Of<IDateTimeProvider>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }
}
