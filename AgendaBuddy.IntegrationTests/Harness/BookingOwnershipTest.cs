using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgendaBuddy.Library.Entities;
using AgendaBuddy.Library.Services;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// The appointment write routes authorise against the STORED appointment and store only what the caller owns.
/// </summary>
/// <remarks>
/// <para>
/// PUT and DELETE on <c>/api/v1/booking/appointments/</c> used to check ownership against the participant emails in
/// the request BODY and then act on the body's identifier — so anyone who wrote their own address into the body
/// could cancel or move any appointment whose identifier they knew, and a cancelling stranger took the provider's
/// path: no notice period, and the customer's payment released.
/// </para>
/// <para>
/// POST bound a whole <see cref="AppointmentEntity"/> and stored it, so a caller could book straight into
/// <c>Booked</c>, block a provider's whole date with <c>dayOff</c>, reuse an identifier, or set their own price.
/// </para>
/// </remarks>
[Collection(HarnessCollection.Name)]
public class BookingOwnershipTest(ServiceHostFixture<BookingAnchor> host, CryptoSessionFixture crypto)
    : IClassFixture<ServiceHostFixture<BookingAnchor>>
{
    private const string Provider = "ownership-provider@example.com";
    private const string Customer = "ownership-customer@example.com";
    private const string Stranger = "ownership-stranger@example.com";
    private const string Victim = "ownership-victim-appointment";

    private readonly TokenFactory _tokens = new(crypto);

    private static DateTime NextWeekday(int hour)
    {
        var date = DateTime.UtcNow.Date.AddDays(3);
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) date = date.AddDays(1);
        return date.AddHours(hour);
    }

    private static readonly DateTime VictimStart = NextWeekday(10);

    private async Task<ServiceHost> StartAsync(AppointmentStatus status = AppointmentStatus.Booked)
    {
        var service = host.StartService("Production", new Dictionary<string, string>
        {
            [PaymentGatewayFactory.ModeConfigurationKey] = nameof(PaymentGatewayMode.Recording)
        });

        var appointment = new AppointmentEntity
        {
            Id = ObjectId.GenerateNewId(),
            Identifier = Victim,
            EmailProvider = Provider,
            EmailCustomer = Customer,
            Start = VictimStart,
            End = VictimStart.AddHours(1),
            AppointmentStatus = status
        };
        await service.Database.GetCollection<AppointmentEntity>("appointments").InsertOneAsync(appointment);

        await service.Database.GetCollection<ProviderEntity>("providers").InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Owner",
            LastName = "Provider",
            Email = Provider,
            TimeZoneId = "UTC",
            Professions = ["Coaching"],
            ServiceEntities =
            [
                new ServiceEntity("Consultation", "One hour", 50m)
                {
                    ProfessionName = "Coaching",
                    DurationMinutes = 60,
                    IsActive = true
                }
            ],
            AppointmentEntities = [appointment]
        });

        await service.Database.GetCollection<PaymentEntity>("payments").InsertOneAsync(
            new PaymentEntity(Victim, Provider, Customer, 100m)
            {
                Id = ObjectId.GenerateNewId(),
                AmountMinor = 10000,
                ProviderAmountMinor = 9000,
                ApplicationFeeMinor = 1000,
                StripePaymentIntentId = "local_authorized",
                Status = PaymentStatus.Authorized
            });

        return service;
    }

    private HttpRequestMessage Authorised(HttpMethod method, string path, string subject, string role, object? body)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.CreateToken(subject, role));
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<AppointmentEntity> VictimAsync(ServiceHost service) =>
        await service.Database.GetCollection<AppointmentEntity>("appointments")
            .Find(Builders<AppointmentEntity>.Filter.Eq(a => a.Identifier, Victim)).SingleAsync();

    private static async Task<PaymentStatus> VictimPaymentAsync(ServiceHost service) =>
        (await service.Database.GetCollection<PaymentEntity>("payments")
            .Find(Builders<PaymentEntity>.Filter.Eq(p => p.AppointmentIdentifier, Victim)).SingleAsync()).Status;

    // ── DELETE ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The reported attack: the stranger names themselves in the body, the victim's identifier alongside.</summary>
    [Theory]
    [InlineData(TokenFactory.CustomerRole)]
    [InlineData(TokenFactory.ProviderRole)]
    public async Task AStrangerWithThemselvesInTheBodyCannotCancelSomebodyElsesAppointment(string role)
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Delete, "api/v1/booking/appointments/", Stranger, role,
            new { identifier = Victim, emailProvider = Stranger, emailCustomer = Stranger }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(AppointmentStatus.Booked, (await VictimAsync(service)).AppointmentStatus);
        Assert.Equal(PaymentStatus.Authorized, await VictimPaymentAsync(service));
    }

    /// <summary>The control: the stored provider, with whatever the body says, still cancels.</summary>
    [Fact]
    public async Task TheStoredProviderCancels_WhateverTheBodyNames()
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Delete, "api/v1/booking/appointments/", Provider, TokenFactory.ProviderRole,
            new { identifier = Victim, emailProvider = Stranger, emailCustomer = Stranger }));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(AppointmentStatus.Cancelled, (await VictimAsync(service)).AppointmentStatus);
    }

    // ── PUT ────────────────────────────────────────────────────────────────────────────────────────

    private object MoveBody(DateTime start, string bodyEmail) => new
    {
        identifier = Victim,
        emailProvider = bodyEmail,
        emailCustomer = bodyEmail,
        start,
        end = start.AddHours(1)
    };

    [Fact]
    public async Task AStrangerWithThemselvesInTheBodyCannotMoveSomebodyElsesAppointment()
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Put, "api/v1/booking/appointments/", Stranger, TokenFactory.ProviderRole,
            MoveBody(VictimStart.AddHours(3), Stranger)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(VictimStart, (await VictimAsync(service)).Start);
    }

    /// <summary>The calendar is the provider's: a customer asks through reschedule-request instead.</summary>
    [Fact]
    public async Task TheCustomerCannotMoveTheSessionOutright()
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Put, "api/v1/booking/appointments/", Customer, TokenFactory.CustomerRole,
            MoveBody(VictimStart.AddHours(3), Customer)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(VictimStart, (await VictimAsync(service)).Start);
    }

    [Fact]
    public async Task TheProviderCannotMoveASessionOutsideTheirWorkingHours()
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Put, "api/v1/booking/appointments/", Provider, TokenFactory.ProviderRole,
            MoveBody(VictimStart.Date.AddHours(3), Provider)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(VictimStart, (await VictimAsync(service)).Start);
    }

    [Fact]
    public async Task TheProviderCannotMoveASessionOntoAnotherOne()
    {
        using var service = await StartAsync();
        var other = new AppointmentEntity
        {
            Id = ObjectId.GenerateNewId(),
            Identifier = "ownership-other",
            EmailProvider = Provider,
            EmailCustomer = "someone-else@example.com",
            Start = VictimStart.AddHours(3),
            End = VictimStart.AddHours(4),
            AppointmentStatus = AppointmentStatus.Booked
        };
        await service.Database.GetCollection<AppointmentEntity>("appointments").InsertOneAsync(other);
        await service.Database.GetCollection<ProviderEntity>("providers").UpdateOneAsync(
            Builders<ProviderEntity>.Filter.Eq(p => p.Email, Provider),
            Builders<ProviderEntity>.Update.Push(p => p.AppointmentEntities, other));

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Put, "api/v1/booking/appointments/", Provider, TokenFactory.ProviderRole,
            MoveBody(VictimStart.AddHours(3), Provider)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(VictimStart, (await VictimAsync(service)).Start);
    }

    [Fact]
    public async Task TheProviderMovesTheSessionInsideTheirHours()
    {
        using var service = await StartAsync();

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Put, "api/v1/booking/appointments/", Provider, TokenFactory.ProviderRole,
            MoveBody(VictimStart.AddHours(3), Provider)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var stored = await VictimAsync(service);
        Assert.Equal(VictimStart.AddHours(3), stored.Start);
        Assert.Equal(Customer, stored.EmailCustomer);
    }

    // ── POST ───────────────────────────────────────────────────────────────────────────────────────

    private static object ForgedBooking(DateTime start, string? serviceName = null) => new
    {
        identifier = Victim,
        id = ObjectId.GenerateNewId().ToString(),
        emailProvider = Provider,
        emailCustomer = Customer,
        start,
        end = start.AddHours(1),
        // Integers, because no JsonStringEnumConverter is registered: 2 == Completed.
        appointmentStatus = 2,
        dayOff = true,
        serviceName,
        serviceFee = 0.01m,
        paymentAmountMinor = 1,
        paymentCurrency = "xxx",
        pricingVersion = 99,
        proposedStart = start.AddDays(1),
        proposedBy = Customer,
        previousStart = start.AddDays(-1)
    };

    [Fact]
    public async Task AForgedBookingIsStoredAsAPlainRequest()
    {
        using var service = await StartAsync();
        var start = NextWeekday(14);

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Post, "api/v1/booking/appointments", Customer, TokenFactory.CustomerRole,
            ForgedBooking(start)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var stored = await service.Database.GetCollection<AppointmentEntity>("appointments")
            .Find(Builders<AppointmentEntity>.Filter.Eq(a => a.Start, start)).SingleAsync();
        Assert.NotEqual(Victim, stored.Identifier);
        Assert.Equal(AppointmentStatus.Requested, stored.AppointmentStatus);
        Assert.False(stored.DayOff);
        Assert.Null(stored.PaymentAmountMinor);
        Assert.Null(stored.PaymentCurrency);
        Assert.Null(stored.ServiceFee);
        Assert.Null(stored.PricingVersion);
        Assert.Null(stored.ProposedStart);
        Assert.Null(stored.ProposedBy);
        Assert.Null(stored.PreviousStart);

        // The victim's identifier was not reused, so the existing appointment is untouched.
        Assert.Equal(VictimStart, (await VictimAsync(service)).Start);
        Assert.Equal(AppointmentStatus.Booked, (await VictimAsync(service)).AppointmentStatus);
    }

    [Fact]
    public async Task ANamedServiceIsPricedFromTheProvidersCatalogue_NotTheBody()
    {
        using var service = await StartAsync();
        var start = NextWeekday(15);

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Post, "api/v1/booking/appointments", Customer, TokenFactory.CustomerRole,
            ForgedBooking(start, "Consultation")));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var stored = await service.Database.GetCollection<AppointmentEntity>("appointments")
            .Find(Builders<AppointmentEntity>.Filter.Eq(a => a.Start, start)).SingleAsync();
        Assert.Equal(5000, stored.PaymentAmountMinor);
        Assert.Equal(50m, stored.ServiceFee);
        Assert.Equal(AppointmentStatus.Requested, stored.AppointmentStatus);
    }

    /// <summary>The role has to match the side of the appointment the caller claims to be.</summary>
    [Theory]
    [InlineData(Customer, TokenFactory.ProviderRole)]
    [InlineData(Provider, TokenFactory.CustomerRole)]
    public async Task BookingAsTheWrongSideOfTheAppointmentIsForbidden(string caller, string role)
    {
        using var service = await StartAsync();
        var start = NextWeekday(13);

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Post, "api/v1/booking/appointments", caller, role,
            new { emailProvider = Provider, emailCustomer = Customer, start, end = start.AddHours(1) }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TheProviderMayStillBookAClientOntoTheirOwnCalendar()
    {
        using var service = await StartAsync();
        var start = NextWeekday(13);

        var response = await service.Client.SendAsync(Authorised(
            HttpMethod.Post, "api/v1/booking/appointments", Provider, TokenFactory.ProviderRole,
            new { emailProvider = Provider, emailCustomer = Customer, start, end = start.AddHours(1) }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ── existence oracle ───────────────────────────────────────────────────────────────────────────

    /// <summary>A third party is answered exactly as an unknown identifier is.</summary>
    [Theory]
    [InlineData("POST", "status", """{"status":"Booked"}""")]
    [InlineData("POST", "reschedule", """{"newStartUtc":"2031-01-06T10:00:00Z"}""")]
    [InlineData("POST", "reschedule-request", """{"newStartUtc":"2031-01-06T10:00:00Z"}""")]
    [InlineData("POST", "reschedule-answer", """{"approve":true}""")]
    [InlineData("GET", "payment", null)]
    public async Task AStrangerGetsTheSameAnswerAsForAnUnknownIdentifier(string method, string route, string? body)
    {
        using var service = await StartAsync();

        HttpRequestMessage Request(string identifier)
        {
            var request = new HttpRequestMessage(
                new HttpMethod(method), $"api/v1/booking/appointments/{identifier}/{route}");
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", _tokens.CreateToken(Stranger, TokenFactory.ProviderRole));
            if (body is not null)
                request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            return request;
        }

        var foreign = await service.Client.SendAsync(Request(Victim));
        var unknown = await service.Client.SendAsync(Request("no-such-appointment"));

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(unknown.StatusCode, foreign.StatusCode);
        Assert.Equal(AppointmentStatus.Booked, (await VictimAsync(service)).AppointmentStatus);
    }
}
