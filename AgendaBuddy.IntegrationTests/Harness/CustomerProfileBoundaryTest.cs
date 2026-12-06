using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgendaBuddy.Library.Entities;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// Who may read, create and rewrite a customer profile, against a real database.
/// </summary>
/// <remarks>
/// Every read test seeds a customer carrying a phone number, Stripe ids, a card and consent timestamps, and asserts
/// on those literal values being absent from the body — a status code alone would pass a route that answered 200
/// with the whole entity.
/// </remarks>
[Collection(HarnessCollection.Name)]
public class CustomerProfileBoundaryTest(ServiceHostFixture<CustomerAnchor> host, CryptoSessionFixture crypto)
    : IClassFixture<ServiceHostFixture<CustomerAnchor>>
{
    private const string Alice = "alice@example.com";
    private const string Bob = "bob@example.com";
    private const string Coach = "coach@example.com";
    private const string Stranger = "stranger-provider@example.com";

    private const string AlicePhone = "+15550142";
    private const string AliceStripe = "cus_alice_secret";
    private const string AliceCard = "9876";

    private readonly TokenFactory _tokens = new(crypto);

    private HttpRequestMessage Request(HttpMethod method, string path, string subject, string role, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.CreateToken(subject, role));
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    private static IMongoCollection<CustomerEntity> Customers(ServiceHost service) =>
        service.Database.GetCollection<CustomerEntity>("customers");

    private static async Task SeedAliceAsync(ServiceHost service, params string[] subscriptions) =>
        await Customers(service).InsertOneAsync(new CustomerEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Alice",
            LastName = "Liddell",
            Email = Alice,
            PhoneNumber = AlicePhone,
            StripeCustomerId = AliceStripe,
            StripeDefaultPaymentMethodId = "pm_alice_secret",
            PaymentMethodLast4 = AliceCard,
            PaymentMethodLabel = $"Visa {AliceCard}",
            TermsAcceptedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            SubscribedProviderCollection = subscriptions.ToList(),
            AppointmentCollection = ["alice-appointment"]
        });

    /// <summary>
    /// What no provider ever sees. The phone number is deliberately not here: a provider is shown it for their
    /// own clients only, and the unrelated-caller tests assert its absence separately.
    /// </summary>
    private static void AssertNoPrivateFields(string body)
    {
        Assert.DoesNotContain(AliceStripe, body);
        Assert.DoesNotContain("pm_alice_secret", body);
        Assert.DoesNotContain(AliceCard, body);
        Assert.DoesNotContain("termsAcceptedAt", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice-appointment", body);
    }

    // ── GET /api/v1/customers/{email} ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnotherCustomerCannotReadAProfile()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Bob, TokenFactory.CustomerRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Liddell", body);
        Assert.DoesNotContain(AlicePhone, body);
        AssertNoPrivateFields(body);
    }

    [Fact]
    public async Task AnUnrelatedProviderCannotReadAProfile()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Stranger, TokenFactory.ProviderRole));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(AlicePhone, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ARelatedProviderGetsTheContactProjectionOnly()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach, "another-coach@example.com");

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Coach, TokenFactory.ProviderRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Liddell", body);
        Assert.Contains(AlicePhone, body);
        AssertNoPrivateFields(body);
        Assert.DoesNotContain("another-coach", body);
    }

    [Fact]
    public async Task TheOwnerStillReadsTheirWholeRecord()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Alice, TokenFactory.CustomerRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(AlicePhone, body);
    }

    [Fact]
    public async Task TheOwnersCachedReadIsNotServedToAnotherCaller()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        // The owner's read populates the cache with the full entity; the next caller must still be refused.
        await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Alice, TokenFactory.CustomerRole));
        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, $"api/v1/customers/{Alice}", Bob, TokenFactory.CustomerRole));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        AssertNoPrivateFields(await response.Content.ReadAsStringAsync());
    }

    // ── GET /api/v1/customers ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASelfRegisteredProviderSeesNoCustomers()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, "api/v1/customers", Stranger, TokenFactory.ProviderRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Alice, body);
        Assert.DoesNotContain("Liddell", body);
        AssertNoPrivateFields(body);
    }

    [Fact]
    public async Task AProviderSeesTheirOwnSubscribersWithoutPrivateFields()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach, "another-coach@example.com");
        await Customers(service).InsertOneAsync(new CustomerEntity
        {
            Id = ObjectId.GenerateNewId(), FirstName = "Bob", LastName = "Unrelated", Email = Bob
        });

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, "api/v1/customers", Coach, TokenFactory.ProviderRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(Alice, body);
        Assert.DoesNotContain(Bob, body);
        AssertNoPrivateFields(body);
        Assert.DoesNotContain("another-coach", body);
        // The caller's own entry survives, because it is what the client's Message button is gated on.
        Assert.Contains(Coach, body);
    }

    [Fact]
    public async Task AProviderSeesTheirAppointmentCounterparties()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service);
        await service.Database.GetCollection<ProviderEntity>("providers").InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Coach",
            LastName = "Carter",
            Email = Coach,
            AppointmentEntities =
            [
                new AppointmentEntity { Identifier = Guid.NewGuid().ToString(), EmailCustomer = Alice, EmailProvider = Coach }
            ]
        });

        var response = await service.Client.SendAsync(
            Request(HttpMethod.Get, "api/v1/customers", Coach, TokenFactory.ProviderRole));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains(Alice, body);
        AssertNoPrivateFields(body);
    }

    // ── POST /api/v1/customers ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreatingAProfileUnderAnotherAddressIsForbidden()
    {
        using var service = host.StartService();

        var response = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Bob,
            TokenFactory.CustomerRole, new { email = Alice, firstName = "Squat", lastName = "Ter" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await Customers(service).CountDocumentsAsync(FilterDefinition<CustomerEntity>.Empty));
    }

    [Fact]
    public async Task AProviderCannotCreateACustomerProfile()
    {
        using var service = host.StartService();

        var response = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Coach,
            TokenFactory.ProviderRole, new { email = Coach, firstName = "Coach", lastName = "Carter" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ForgedServerOwnedFieldsOnCreateAreNotPersisted()
    {
        using var service = host.StartService();

        var response = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Bob,
            TokenFactory.CustomerRole, new
            {
                email = Bob,
                firstName = "Bob",
                lastName = "Builder",
                phoneNumber = "+15550177",
                subscribedProviderCollection = new[] { Coach },
                appointmentCollection = new[] { "forged" },
                stripeCustomerId = "cus_forged",
                stripeDefaultPaymentMethodId = "pm_forged",
                paymentMethodLast4 = "4242",
                termsAcceptedAt = "2020-01-01T00:00:00Z",
                privacyAcceptedAt = "2020-01-01T00:00:00Z"
            }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var stored = await Customers(service).Find(c => c.Email == Bob).SingleAsync();
        Assert.Equal("+15550177", stored.PhoneNumber);
        Assert.Empty(stored.SubscribedProviderCollection!);
        Assert.Empty(stored.AppointmentCollection!);
        Assert.Null(stored.StripeCustomerId);
        Assert.Null(stored.StripeDefaultPaymentMethodId);
        Assert.Null(stored.PaymentMethodLast4);
        Assert.Null(stored.TermsAcceptedAt);
        Assert.Null(stored.PrivacyAcceptedAt);
    }

    [Fact]
    public async Task AForgedSubscriptionOnCreateDoesNotOpenMessaging()
    {
        using var service = host.StartService();
        await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Bob, TokenFactory.CustomerRole,
            new { email = Bob, firstName = "Bob", lastName = "Builder", subscribedProviderCollection = new[] { Coach } }));

        var send = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/messages", Bob,
            TokenFactory.CustomerRole, new { recipientEmail = Coach, body = "unsolicited" }));

        Assert.Equal(HttpStatusCode.Forbidden, send.StatusCode);
    }

    // ── PUT /api/v1/customers/{email} ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UpdatingKeepsTheStoredEmailAndEveryServerOwnedField()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var response = await service.Client.SendAsync(Request(HttpMethod.Put, $"api/v1/customers/{Alice}", Alice,
            TokenFactory.CustomerRole, new
            {
                email = "alice-fork@example.com",
                firstName = "Alicia",
                lastName = "Liddell",
                phoneNumber = "+15550143",
                subscribedProviderCollection = new[] { Stranger },
                stripeCustomerId = "cus_forged",
                paymentMethodLast4 = "4242",
                termsAcceptedAt = (string?)null,
                privacyAcceptedAt = "2020-01-01T00:00:00Z"
            }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(0, await Customers(service).CountDocumentsAsync(c => c.Email == "alice-fork@example.com"));
        var stored = await Customers(service).Find(c => c.Email == Alice).SingleAsync();
        Assert.Equal("Alicia", stored.FirstName);
        Assert.Equal("+15550143", stored.PhoneNumber);
        Assert.Equal([Coach], stored.SubscribedProviderCollection);
        Assert.Equal(AliceStripe, stored.StripeCustomerId);
        Assert.Equal(AliceCard, stored.PaymentMethodLast4);
        Assert.Equal(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), stored.TermsAcceptedAt);
        Assert.Null(stored.PrivacyAcceptedAt);
    }

    // ── /api/v1/messages ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheInboxIsBounded()
    {
        using var service = host.StartService();
        var start = DateTime.UtcNow.AddDays(-1);
        await service.Database.GetCollection<MessageEntity>("messages").InsertManyAsync(
            Enumerable.Range(0, 250).Select(i => new MessageEntity
            {
                Id = ObjectId.GenerateNewId(),
                SenderEmail = Coach,
                RecipientEmail = Alice,
                Body = $"message {i}",
                SentAt = start.AddSeconds(i),
                ThreadId = $"{Alice}::{Coach}"
            }));

        var inbox = await (await service.Client.SendAsync(
                Request(HttpMethod.Get, "api/v1/messages", Alice, TokenFactory.CustomerRole)))
            .Content.ReadFromJsonAsync<List<MessageEntity>>(HarnessJson.Options);
        var limited = await (await service.Client.SendAsync(
                Request(HttpMethod.Get, "api/v1/messages?limit=5", Alice, TokenFactory.CustomerRole)))
            .Content.ReadFromJsonAsync<List<MessageEntity>>(HarnessJson.Options);
        var thread = await (await service.Client.SendAsync(
                Request(HttpMethod.Get, $"api/v1/messages/thread/{Coach}", Alice, TokenFactory.CustomerRole)))
            .Content.ReadFromJsonAsync<List<MessageEntity>>(HarnessJson.Options);

        Assert.Equal(200, inbox!.Count);
        Assert.Equal("message 249", inbox[^1].Body);
        Assert.Equal("message 50", inbox[0].Body);
        Assert.Equal(["message 245", "message 246", "message 247", "message 248", "message 249"],
            limited!.Select(m => m.Body));
        Assert.Equal(100, thread!.Count);
        Assert.Equal("message 249", thread[^1].Body);
    }

    [Fact]
    public async Task SendingIsRateLimitedPerSender()
    {
        using var service = host.StartService();
        await SeedAliceAsync(service, Coach);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            var response = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/messages", Alice,
                TokenFactory.CustomerRole, new { recipientEmail = Coach, body = $"hello {i}" }));
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(30), status => Assert.Equal(HttpStatusCode.Created, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[30]);

        // Per sender: somebody else is unaffected by Alice's limit.
        await Customers(service).InsertOneAsync(new CustomerEntity
        {
            Id = ObjectId.GenerateNewId(), FirstName = "Bob", LastName = "B", Email = Bob,
            SubscribedProviderCollection = [Coach]
        });
        var other = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/messages", Bob,
            TokenFactory.CustomerRole, new { recipientEmail = Coach, body = "hi" }));
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
    }
}

/// <summary>Who may create and rewrite a provider profile, against a real database.</summary>
[Collection(HarnessCollection.Name)]
public class ProviderProfileBoundaryTest(ServiceHostFixture<ProviderAnchor> host, CryptoSessionFixture crypto)
    : IClassFixture<ServiceHostFixture<ProviderAnchor>>
{
    private const string Coach = "coach@example.com";

    private readonly TokenFactory _tokens = new(crypto);

    private HttpRequestMessage Request(HttpMethod method, string path, object body)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", _tokens.CreateToken(Coach, TokenFactory.ProviderRole));
        return request;
    }

    private static IMongoCollection<ProviderEntity> Providers(ServiceHost service) =>
        service.Database.GetCollection<ProviderEntity>("providers");

    [Fact]
    public async Task ForgedServerOwnedFieldsOnCreateAreNotPersisted()
    {
        using var service = host.StartService();

        var response = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/providers", new
        {
            email = Coach,
            firstName = "Coach",
            lastName = "Carter",
            timeZoneId = "America/Mexico_City",
            stripeConnectedAccountId = "acct_forged",
            stripeChargesEnabled = true,
            stripePayoutsEnabled = true,
            isActive = false,
            subscribedCustomerCollection = new[] { "victim@example.com" },
            termsAcceptedAt = "2020-01-01T00:00:00Z"
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var stored = await Providers(service).Find(p => p.Email == Coach).SingleAsync();
        Assert.Equal("America/Mexico_City", stored.TimeZoneId);
        Assert.Null(stored.StripeConnectedAccountId);
        Assert.False(stored.StripeChargesEnabled);
        Assert.False(stored.StripePayoutsEnabled);
        Assert.True(stored.IsActive);
        Assert.Empty(stored.SubscribedCustomerCollection);
        Assert.Null(stored.TermsAcceptedAt);
    }

    [Fact]
    public async Task UpdatingKeepsTheStoredEmailAndEveryServerOwnedField()
    {
        using var service = host.StartService();
        await Providers(service).InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Coach",
            LastName = "Carter",
            Email = Coach,
            StripeConnectedAccountId = "acct_real",
            IsActive = true,
            SubscribedCustomerCollection = ["real@example.com"],
            Professions = ["Tutor"],
            WorkDayStartHour = 9,
            WorkDayEndHour = 17,
            TermsAcceptedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        var response = await service.Client.SendAsync(Request(HttpMethod.Put, $"api/v1/providers/{Coach}", new
        {
            email = "coach-fork@example.com",
            firstName = "Kenny",
            lastName = "Carter",
            timeZoneId = "Europe/London",
            stripeConnectedAccountId = "acct_forged",
            stripeChargesEnabled = true,
            stripePayoutsEnabled = true,
            isActive = false,
            subscribedCustomerCollection = new[] { "victim@example.com" },
            appointmentEntities = new[]
            {
                new { identifier = "forged", emailCustomer = "victim@example.com", emailProvider = Coach }
            },
            professions = new[] { "Forged" },
            workDayStartHour = 0,
            workDayEndHour = 24,
            termsAcceptedAt = (string?)null
        }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(0, await Providers(service).CountDocumentsAsync(p => p.Email == "coach-fork@example.com"));
        var stored = await Providers(service).Find(p => p.Email == Coach).SingleAsync();
        Assert.Equal("Kenny", stored.FirstName);
        Assert.Equal("Europe/London", stored.TimeZoneId);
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
