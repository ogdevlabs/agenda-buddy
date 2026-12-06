namespace AgendaBuddy.Customer.Tests.Commands;

public class AddCustomerCommandHandlerTest
{
    private static CustomerEntity Customer(string firstName = "Ada", string lastName = "Lovelace", string email = "customer@example.com") => new()
    {
        FirstName = firstName,
        LastName = lastName,
        Email = email
    };

    [Fact]
    public async Task Handle_NoDuplicate_PersistsAndReturnsOk()
    {
        var customer = Customer();
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new AddCustomerCommandHandler(mediator.Object, customerService.Object, eventStore.Object);

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = customer }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        customerService.Verify(c => c.AddCustomerAsync(It.Is<CustomerEntity>(stored => stored.Email == customer.Email)), Times.Once);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Success" && ev.Type == "AddCustomerCommand")), Times.Once);
        mediator.Verify(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Creating a customer reaches no message broker and cannot be made to fail by one being absent.
    /// Topic-per-customer creation used to run here and returned a failure when no broker answered,
    /// which made an unreachable broker block signup outright.
    /// </summary>
    [Fact]
    public async Task Handle_SucceedsWithNoMessageBrokerAnywhere()
    {
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = Customer() }, CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Handle_DuplicateEmailFound_ReturnsFailWithNoPublishAndNoAuditWrite()
    {
        // The duplicate check runs BEFORE mediator.Publish or any event store write -- a duplicate
        // never touches either.
        var customer = Customer();
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync(Customer());
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new AddCustomerCommandHandler(mediator.Object, customerService.Object, eventStore.Object);

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = customer }, CancellationToken.None);

        Assert.True(result.IsFailed);
        customerService.Verify(c => c.AddCustomerAsync(It.IsAny<CustomerEntity>()), Times.Never);
        mediator.Verify(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Never);
        eventStore.Verify(e => e.SaveAsync(It.IsAny<Event>()), Times.Never);
    }

    // ── The email is the identity; a name is not ────────────────────────────────────────────────────

    // Uniqueness is on the EMAIL and nothing else — the same rule AddProviderCommandHandler follows.
    [Fact]
    public async Task Handle_ChecksForADuplicateByEmailAndNotByName()
    {
        BsonDocument? filter = null;
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>()))
                       .Callback<BsonDocument>(f => filter = f)
                       .ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        await handler.Handle(
            new AddCustomerCommand { CustomerEntity = Customer(email: "ada@example.com") },
            CancellationToken.None);

        Assert.NotNull(filter);
        Assert.Equal("ada@example.com", filter!["email"].AsString);
        Assert.False(filter.Contains("first_name"));
        Assert.False(filter.Contains("last_name"));
    }

    // A person holds several addresses and any number of people share a name.
    [Fact]
    public async Task Handle_SameNameDifferentEmail_IsCreated()
    {
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.Is<BsonDocument>(f => f["email"] == "ada.second@example.com")))
                       .ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        var second = Customer(firstName: "Ada", lastName: "Lovelace", email: "ada.second@example.com");
        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = second }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        customerService.Verify(c => c.AddCustomerAsync(It.Is<CustomerEntity>(stored => stored.Email == second.Email)), Times.Once);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), Mock.Of<ICustomerService>(), Mock.Of<IEventStore>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }

    // ── Avatar assignment ───────────────────────────────────────────────────────────────────────────
    // Assigned here, at creation, because it has to be stable for the life of the account. The client falls
    // back to a derivation from the email when this is empty, so a missing assignment is invisible rather than
    // broken -- which is exactly why it needs a test.

    [Fact]
    public async Task Handle_AssignsAnAvatarFromTheCatalog()
    {
        var customer = Customer();
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = customer }, CancellationToken.None);

        Assert.Contains(result.Value.AvatarId, AvatarCatalog.Ids);
    }

    // A caller that chose one has chosen deliberately; creation must not overwrite it.
    [Fact]
    public async Task Handle_KeepsAnAvatarTheCallerAlreadyChose()
    {
        var customer = Customer();
        customer.AvatarId = "avatar_11";
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = customer }, CancellationToken.None);

        Assert.Equal("avatar_11", result.Value.AvatarId);
    }

    // An id this build does not ship is replaced rather than stored, so the client is never asked for a
    // missing asset.
    [Fact]
    public async Task Handle_ReplacesAnAvatarIdItDoesNotRecognise()
    {
        var customer = Customer();
        customer.AvatarId = "avatar_99";
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(new AddCustomerCommand { CustomerEntity = customer }, CancellationToken.None);

        Assert.NotEqual("avatar_99", result.Value.AvatarId);
        Assert.Contains(result.Value.AvatarId, AvatarCatalog.Ids);
    }

    // ── Mass assignment ─────────────────────────────────────────────────────────────────────────────
    // Only names, phone and avatar come from the body. A forged subscription is what opens messaging and the
    // showcase lookup; forged payment and consent fields are records nobody created.

    [Fact]
    public async Task Handle_StoresOnlyTheAllowlistedFields()
    {
        var forged = Customer();
        forged.PhoneNumber = "+15550100";
        forged.SubscribedProviderCollection = ["victim-provider@example.com"];
        forged.AppointmentCollection = ["forged-appointment"];
        forged.StripeCustomerId = "cus_forged";
        forged.StripeDefaultPaymentMethodId = "pm_forged";
        forged.PaymentMethodLabel = "Visa 4242";
        forged.PaymentMethodType = "card";
        forged.PaymentMethodBrand = "visa";
        forged.PaymentMethodLast4 = "4242";
        forged.TermsAcceptedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        forged.PrivacyAcceptedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        CustomerEntity? stored = null;
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.FindCustomerAsync(It.IsAny<BsonDocument>())).ReturnsAsync((CustomerEntity)null!);
        customerService.Setup(c => c.AddCustomerAsync(It.IsAny<CustomerEntity>()))
                       .Callback<CustomerEntity>(entity => stored = entity);
        var handler = new AddCustomerCommandHandler(
            Mock.Of<IMediator>(), customerService.Object, Mock.Of<IEventStore>());

        await handler.Handle(new AddCustomerCommand { CustomerEntity = forged }, CancellationToken.None);

        Assert.NotNull(stored);
        Assert.Equal("Ada", stored!.FirstName);
        Assert.Equal("customer@example.com", stored.Email);
        Assert.Equal("+15550100", stored.PhoneNumber);
        Assert.Empty(stored.SubscribedProviderCollection!);
        Assert.Empty(stored.AppointmentCollection!);
        Assert.Null(stored.StripeCustomerId);
        Assert.Null(stored.StripeDefaultPaymentMethodId);
        Assert.Null(stored.PaymentMethodLabel);
        Assert.Null(stored.PaymentMethodType);
        Assert.Null(stored.PaymentMethodBrand);
        Assert.Null(stored.PaymentMethodLast4);
        Assert.Null(stored.TermsAcceptedAt);
        Assert.Null(stored.PrivacyAcceptedAt);
        Assert.NotEqual(ObjectId.Empty, stored.Id);
    }
}
