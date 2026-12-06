namespace AgendaBuddy.Provider.Tests.Commands;

public class UpdateProviderCommandHandlerTest
{
    private const string ProviderEmail = "provider@example.com";

    private static ProviderEntity Provider(string email) => new()
    {
        FirstName = "Grace",
        LastName = "Hopper",
        Email = email
    };

    [Fact]
    public async Task Handle_RecordExistsAndUpdateSucceeds_ReturnsOkWithProvider()
    {
        var existing = Provider(ProviderEmail);
        var updated = Provider(ProviderEmail);
        var providerService = new Mock<IProviderService>();
        providerService.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        providerService.Setup(p => p.UpdateProviderAsync(existing.Id.ToString(), existing)).ReturnsAsync(true);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateProviderCommandHandler(mediator.Object, providerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateProviderCommand { Email = ProviderEmail, ProviderEntity = updated }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Same(existing, result.Value);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Success" && ev.Type == "UpdateProviderCommand")), Times.Once);
        mediator.Verify(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_NoSuchProvider_ReturnsFailAndWritesFailedAudit()
    {
        var providerService = new Mock<IProviderService>();
        providerService.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync((ProviderEntity)null!);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateProviderCommandHandler(mediator.Object, providerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateProviderCommand { Email = "missing@example.com", ProviderEntity = Provider("missing@example.com") },
            CancellationToken.None);

        Assert.True(result.IsFailed);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed" && ev.Type == "UpdateProviderCommand")), Times.Once);
    }

    [Fact]
    public async Task Handle_RecordExistsButUpdateFails_ReturnsFailWithNoAuditWrite()
    {
        // Pre-existing gap, preserved: no audit write on this branch, unlike the "record not found" branch.
        var existing = Provider(ProviderEmail);
        var updated = Provider(ProviderEmail);
        var providerService = new Mock<IProviderService>();
        providerService.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        providerService.Setup(p => p.UpdateProviderAsync(existing.Id.ToString(), existing)).ReturnsAsync(false);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateProviderCommandHandler(mediator.Object, providerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateProviderCommand { Email = ProviderEmail, ProviderEntity = updated }, CancellationToken.None);

        Assert.True(result.IsFailed);
        eventStore.Verify(e => e.SaveAsync(It.IsAny<Event>()), Times.Never);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new UpdateProviderCommandHandler(Mock.Of<IMediator>(), Mock.Of<IProviderService>(), Mock.Of<IEventStore>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }

    // The body supplies the profile fields and the device time zone, nothing else. A caller choosing the email
    // could fork an identity; choosing the Stripe flags bypassed the payment-ready gate; choosing the embedded
    // appointments or subscribers forged a client roster.
    [Fact]
    public async Task Handle_TakesOnlyProfileFieldsFromTheBody()
    {
        var existing = Provider(ProviderEmail);
        existing.Id = ObjectId.GenerateNewId();
        existing.AvatarId = "avatar_03";
        existing.StripeConnectedAccountId = "acct_real";
        existing.SubscribedCustomerCollection = ["real@example.com"];
        existing.Professions = ["Tutor"];
        existing.WorkDayStartHour = 9;
        existing.WorkDayEndHour = 17;
        existing.TermsAcceptedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var body = new ProviderEntity
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "someone-else@example.com",
            PhoneNumber = "+15550199",
            TimeZoneId = "Europe/London",
            AvatarId = "avatar_20",
            StripeConnectedAccountId = "acct_forged",
            StripeChargesEnabled = true,
            StripePayoutsEnabled = true,
            IsActive = false,
            SubscribedCustomerCollection = ["victim@example.com"],
            AppointmentEntities =
            [
                new AppointmentEntity { Identifier = "forged", EmailCustomer = "victim@example.com", EmailProvider = ProviderEmail }
            ],
            Professions = ["Forged"],
            WorkDayStartHour = 0,
            WorkDayEndHour = 24,
            TermsAcceptedAt = null
        };
        ProviderEntity? stored = null;
        var providerService = new Mock<IProviderService>();
        providerService.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        providerService.Setup(p => p.UpdateProviderAsync(It.IsAny<string>(), It.IsAny<ProviderEntity>()))
                       .Callback<string, ProviderEntity>((_, entity) => stored = entity)
                       .ReturnsAsync(true);
        var handler = new UpdateProviderCommandHandler(
            Mock.Of<IMediator>(), providerService.Object, Mock.Of<IEventStore>());

        await handler.Handle(new UpdateProviderCommand { Email = ProviderEmail, ProviderEntity = body }, CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal("Ada", stored!.FirstName);
        Assert.Equal("+15550199", stored.PhoneNumber);
        Assert.Equal("Europe/London", stored.TimeZoneId);
        Assert.Equal(ProviderEmail, stored.Email);
        Assert.Equal(existing.Id, stored.Id);
        Assert.Equal("avatar_03", stored.AvatarId);
        Assert.Equal("acct_real", stored.StripeConnectedAccountId);
        Assert.False(stored.StripeChargesEnabled);
        Assert.False(stored.StripePayoutsEnabled);
        Assert.True(stored.IsActive);
        Assert.Equal(["real@example.com"], stored.SubscribedCustomerCollection);
        Assert.Empty(stored.AppointmentEntities);
        Assert.Equal(["Tutor"], stored.Professions);
        Assert.Equal(9, stored.WorkDayStartHour);
        Assert.Equal(17, stored.WorkDayEndHour);
        Assert.Equal(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), stored.TermsAcceptedAt);
    }
}
