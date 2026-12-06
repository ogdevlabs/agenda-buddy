using System.Linq;
using System.Text.Json;
using AgendaBuddy.Customer.Domain.Responses;

namespace AgendaBuddy.Customer.Tests.Queries;

public class GetCustomersQueryHandlerTest
{
    private const string ProviderEmail = "provider@example.com";

    private static CustomerEntity Customer(string email) => new()
    {
        FirstName = "Ada",
        LastName = "Lovelace",
        Email = email,
        PhoneNumber = "+15550100",
        StripeCustomerId = "cus_secret",
        StripeDefaultPaymentMethodId = "pm_secret",
        PaymentMethodLast4 = "4242",
        PaymentMethodLabel = "Visa 4242",
        TermsAcceptedAt = DateTime.UtcNow,
        AppointmentCollection = ["appt-1"],
        SubscribedProviderCollection = [ProviderEmail, "someone-else@example.com"]
    };

    private static ProviderEntity ProviderWithAppointmentsFor(params string[] customerEmails) => new()
    {
        FirstName = "P",
        LastName = "Q",
        Email = ProviderEmail,
        AppointmentEntities = customerEmails.Select(email => new AppointmentEntity
        {
            Identifier = Guid.NewGuid().ToString(),
            EmailCustomer = email,
            EmailProvider = ProviderEmail
        }).ToList()
    };

    private static GetCustomersQueryHandler Handler(
        Mock<ICustomerService> customers, Mock<IProviderService> providers, Mock<IEventStore>? eventStore = null) =>
        new(Mock.Of<IMediator>(), customers.Object, providers.Object, (eventStore ?? new Mock<IEventStore>()).Object);

    [Fact]
    public async Task Handle_CustomersExist_ReturnsOkWithPagedResponseAndSuccessAudit()
    {
        var customers = new List<CustomerEntity> { Customer("a@example.com"), Customer("b@example.com") };
        var page = PageRequest.Clamp(1, 25);
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.GetPagedRelatedCustomersAsync(
                ProviderEmail, It.IsAny<IReadOnlyCollection<string>>(), page.Skip, page.PageSize))
            .ReturnsAsync(((IEnumerable<CustomerEntity>)customers, (long)customers.Count));
        var eventStore = new Mock<IEventStore>();
        var mediator = new Mock<IMediator>();
        var handler = new GetCustomersQueryHandler(
            mediator.Object, customerService.Object, new Mock<IProviderService>().Object, eventStore.Object);

        var result = await handler.Handle(
            new GetCustomersQuery { Page = page, ProviderEmail = ProviderEmail }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value.Items.Count());
        Assert.Equal(2, result.Value.TotalCount);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Success" && ev.Type == "GetCustomersQuery")), Times.Once);
        mediator.Verify(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_ScopesTheReadToTheProvidersOwnAppointmentCounterparties()
    {
        var page = PageRequest.Clamp(1, 25);
        var providerService = new Mock<IProviderService>();
        providerService.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>()))
            .ReturnsAsync(ProviderWithAppointmentsFor("booked@example.com", "BOOKED@example.com", ""));
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.GetPagedRelatedCustomersAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(((IEnumerable<CustomerEntity>)[], 0L));

        await Handler(customerService, providerService).Handle(
            new GetCustomersQuery { Page = page, ProviderEmail = ProviderEmail }, CancellationToken.None);

        customerService.Verify(c => c.GetPagedRelatedCustomersAsync(
            ProviderEmail,
            It.Is<IReadOnlyCollection<string>>(emails => emails.Count == 1 && emails.Contains("booked@example.com")),
            page.Skip, page.PageSize), Times.Once);
        customerService.Verify(c => c.GetPagedCustomersAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ProjectsEveryRowWithNoPhonePaymentConsentOrOtherSubscriptions()
    {
        var page = PageRequest.Clamp(1, 25);
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.GetPagedRelatedCustomersAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(((IEnumerable<CustomerEntity>)[Customer("a@example.com")], 1L));

        var result = await Handler(customerService, new Mock<IProviderService>()).Handle(
            new GetCustomersQuery { Page = page, ProviderEmail = ProviderEmail }, CancellationToken.None);

        var contact = Assert.Single(result.Value.Items);
        Assert.Equal("a@example.com", contact.Email);
        Assert.Equal([ProviderEmail], contact.SubscribedProviderCollection);

        var json = JsonSerializer.Serialize(contact);
        Assert.DoesNotContain("+15550100", json);
        Assert.DoesNotContain("cus_secret", json);
        Assert.DoesNotContain("pm_secret", json);
        Assert.DoesNotContain("4242", json);
        Assert.DoesNotContain("someone-else", json);
        Assert.DoesNotContain("appt-1", json);
        Assert.DoesNotContain("Accepted", json);
    }

    [Fact]
    public async Task Handle_NoCustomers_StillReturnsOkWithEmptyPageButWritesFailedAudit()
    {
        // An empty page is a successful 200, never a Result.Fail -- the "Failed" audit here is an AUDIT
        // distinction only, not a control-flow one.
        var page = PageRequest.Clamp(1, 25);
        var customerService = new Mock<ICustomerService>();
        customerService.Setup(c => c.GetPagedRelatedCustomersAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), page.Skip, page.PageSize))
            .ReturnsAsync(((IEnumerable<CustomerEntity>)new List<CustomerEntity>(), 0L));
        var eventStore = new Mock<IEventStore>();

        var result = await Handler(customerService, new Mock<IProviderService>(), eventStore).Handle(
            new GetCustomersQuery { Page = page, ProviderEmail = ProviderEmail }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Items);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed" && ev.Type == "GetCustomersQuery")), Times.Once);
    }

    [Fact]
    public async Task Handle_NullRequest_ThrowsArgumentNullException()
    {
        var handler = new GetCustomersQueryHandler(
            Mock.Of<IMediator>(), Mock.Of<ICustomerService>(), Mock.Of<IProviderService>(), Mock.Of<IEventStore>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.Handle(null!, CancellationToken.None));
    }
}

public class GetCustomerContactQueryHandlerTest
{
    private const string ProviderEmail = "provider@example.com";

    private static CustomerEntity Customer(params string[] subscriptions) => new()
    {
        FirstName = "Ada",
        LastName = "Lovelace",
        Email = "ada@example.com",
        PhoneNumber = "+15550100",
        SubscribedProviderCollection = subscriptions.ToList()
    };

    private static Mock<IProviderService> ProviderWithAppointmentsFor(params string[] customerEmails)
    {
        var providers = new Mock<IProviderService>();
        providers.Setup(p => p.FindProvidersAsync(It.IsAny<BsonDocument>())).ReturnsAsync(new ProviderEntity
        {
            FirstName = "P",
            LastName = "Q",
            Email = ProviderEmail,
            AppointmentEntities = customerEmails.Select(email => new AppointmentEntity
            {
                Identifier = Guid.NewGuid().ToString(),
                EmailCustomer = email,
                EmailProvider = ProviderEmail
            }).ToList()
        });
        return providers;
    }

    [Fact]
    public async Task Handle_ASubscriber_IsReturnedAsAContact()
    {
        var handler = new GetCustomerContactQueryHandler(ProviderWithAppointmentsFor().Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(
            new GetCustomerContactQuery { Customer = Customer("PROVIDER@example.com"), ProviderEmail = ProviderEmail },
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("ada@example.com", result.Value.Email);
        Assert.DoesNotContain("+15550100", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task Handle_AnAppointmentCounterparty_IsReturnedAsAContact()
    {
        var handler = new GetCustomerContactQueryHandler(
            ProviderWithAppointmentsFor("ada@example.com").Object, Mock.Of<IEventStore>());

        var result = await handler.Handle(
            new GetCustomerContactQuery { Customer = Customer(), ProviderEmail = ProviderEmail }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.SubscribedProviderCollection);
    }

    [Fact]
    public async Task Handle_AnUnrelatedProvider_Fails()
    {
        var eventStore = new Mock<IEventStore>();
        var handler = new GetCustomerContactQueryHandler(
            ProviderWithAppointmentsFor("someone@example.com").Object, eventStore.Object);

        var result = await handler.Handle(
            new GetCustomerContactQuery { Customer = Customer("other@example.com"), ProviderEmail = ProviderEmail },
            CancellationToken.None);

        Assert.True(result.IsFailed);
        eventStore.Verify(e => e.SaveAsync(It.Is<Event>(ev => ev.Status == "Failed")), Times.Once);
    }
}
