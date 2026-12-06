namespace AgendaBuddy.Customer.Tests.Commands;

public class UpdateCustomerCommandHandlerTest
{
    private const string CustomerEmail = "customer@example.com";

    private static CustomerEntity Customer(string email) => new()
    {
        FirstName = "Ada",
        LastName = "Lovelace",
        Email = email
    };

    [Fact]
    public async Task Handle_RecordExistsAndUpdateSucceeds_ReturnsOkWithCustomer()
    {
        var existing = Customer(CustomerEmail);
        var updated = Customer(CustomerEmail);
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        customerService.Setup(c => c.UpdateCustomerAsync(existing.Id.ToString(), existing)).ReturnsAsync(true);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateCustomerCommandHandler(mediator.Object, customerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateCustomerCommand { Email = CustomerEmail, CustomerEntity = updated }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Same(existing, result.Value);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Success" && ev.Type == "UpdateCustomerCommand")), Times.Once);
        mediator.Verify(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_NoSuchCustomer_ReturnsFailAndWritesFailedAudit()
    {
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateCustomerCommandHandler(mediator.Object, customerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateCustomerCommand { Email = "missing@example.com", CustomerEntity = Customer("missing@example.com") },
            CancellationToken.None);

        Assert.True(result.IsFailed);
        // The audit Type here is literally "UpdateProviderCommand" -- a pre-existing copy-paste defect,
        // out of scope to fix. Pinned here, not corrected.
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed" && ev.Type == "UpdateProviderCommand")), Times.Once);
    }

    [Fact]
    public async Task Handle_RecordExistsButUpdateFails_ReturnsFailWithNoAuditWrite()
    {
        // Pre-existing gap, preserved: no audit write on this branch, unlike the "record not found" branch.
        var existing = Customer(CustomerEmail);
        var updated = Customer(CustomerEmail);
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        customerService.Setup(c => c.UpdateCustomerAsync(existing.Id.ToString(), existing)).ReturnsAsync(false);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new UpdateCustomerCommandHandler(mediator.Object, customerService.Object, eventStore.Object);

        var result = await handler.Handle(
            new UpdateCustomerCommand { Email = CustomerEmail, CustomerEntity = updated }, CancellationToken.None);

        Assert.True(result.IsFailed);
        eventStore.Verify(e => e.SaveAsync(It.IsAny<Event>()), Times.Never);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new UpdateCustomerCommandHandler(Mock.Of<IMediator>(), Mock.Of<ICustomerService>(), Mock.Of<IEventStore>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }

    // The body supplies the profile fields and nothing else. Everything server-owned -- the email identity,
    // subscriptions, appointments, avatar, consent and payment details -- comes from the stored record.
    [Fact]
    public async Task Handle_TakesOnlyProfileFieldsFromTheBody()
    {
        var existing = Customer(CustomerEmail);
        existing.Id = ObjectId.GenerateNewId();
        existing.AvatarId = "avatar_03";
        existing.SubscribedProviderCollection = ["real-provider@example.com"];
        existing.AppointmentCollection = ["real-appointment"];
        existing.StripeCustomerId = "cus_real";
        existing.PaymentMethodLast4 = "1111";
        existing.TermsAcceptedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var body = new CustomerEntity
        {
            FirstName = "Grace",
            LastName = "Hopper",
            Email = "someone-else@example.com",
            PhoneNumber = "+15550199",
            AvatarId = "avatar_20",
            SubscribedProviderCollection = ["victim-provider@example.com"],
            AppointmentCollection = ["forged"],
            StripeCustomerId = "cus_forged",
            PaymentMethodLast4 = "4242",
            TermsAcceptedAt = null,
            PrivacyAcceptedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        CustomerEntity? stored = null;
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync(existing);
        customerService.Setup(c => c.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<CustomerEntity>()))
                       .Callback<string, CustomerEntity>((_, entity) => stored = entity)
                       .ReturnsAsync(true);
        var handler = new UpdateCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        await handler.Handle(new UpdateCustomerCommand { Email = CustomerEmail, CustomerEntity = body }, CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal("Grace", stored!.FirstName);
        Assert.Equal("Hopper", stored.LastName);
        Assert.Equal("+15550199", stored.PhoneNumber);
        Assert.Equal(CustomerEmail, stored.Email);
        Assert.Equal(existing.Id, stored.Id);
        Assert.Equal("avatar_03", stored.AvatarId);
        Assert.Equal(["real-provider@example.com"], stored.SubscribedProviderCollection);
        Assert.Equal(["real-appointment"], stored.AppointmentCollection);
        Assert.Equal("cus_real", stored.StripeCustomerId);
        Assert.Equal("1111", stored.PaymentMethodLast4);
        Assert.Equal(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), stored.TermsAcceptedAt);
        Assert.Null(stored.PrivacyAcceptedAt);
    }
}
