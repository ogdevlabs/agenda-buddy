using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgendaBuddy.Library.Accounts;
using AgendaBuddy.Library.Entities;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AgendaBuddy.IntegrationTests.Harness;

/// <summary>
/// An email address is one identity whatever casing the client sent, over real HTTP against a real database.
/// </summary>
/// <remarks>
/// <para>
/// Identity issues the JWT <c>sub</c> lower-cased and ownership compares case-insensitively, but every domain
/// lookup is an exact match. Before normalisation a profile created with <c>Alice@Example.COM</c> by its own
/// (lower-case) owner was invisible to that owner's reads, could coexist with a second <c>alice@…</c> profile,
/// and survived account erasure.
/// </para>
/// <para>
/// ⚠️ Legacy rows are seeded as raw <see cref="BsonDocument"/>s, never through the entity types: the entities now
/// normalise on assignment, so a typed insert could not produce the mixed-case row these tests need.
/// </para>
/// </remarks>
[Collection(HarnessCollection.Name)]
public class EmailNormalisationTest :
    IClassFixture<ServiceHostFixture<CustomerAnchor>>,
    IClassFixture<ServiceHostFixture<BookingAnchor>>,
    IClassFixture<ServiceHostFixture<CalendarAnchor>>
{
    private const string Owner = "alice@example.com";
    private const string OwnerMixed = "Alice@Example.COM";
    private const string Provider = "coach@example.com";
    private const string ProviderMixed = "Coach@Example.com";

    private readonly ServiceHostFixture<CustomerAnchor> _customerHost;
    private readonly ServiceHostFixture<BookingAnchor> _bookingHost;
    private readonly ServiceHostFixture<CalendarAnchor> _calendarHost;
    private readonly TokenFactory _tokens;

    public EmailNormalisationTest(
        ServiceHostFixture<CustomerAnchor> customerHost,
        ServiceHostFixture<BookingAnchor> bookingHost,
        ServiceHostFixture<CalendarAnchor> calendarHost,
        CryptoSessionFixture crypto)
    {
        _customerHost = customerHost;
        _bookingHost = bookingHost;
        _calendarHost = calendarHost;
        _tokens = new TokenFactory(crypto);
    }

    private HttpRequestMessage Request(HttpMethod method, string route, string caller, string role, object? body = null)
    {
        var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.CreateToken(caller, role));
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<List<BsonDocument>> RawAsync(ServiceHost service, string collection) =>
        await service.Database.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync();

    // ── profiles ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AProfileCreatedWithAMixedCaseEmailIsReadableByItsLowerCaseOwner()
    {
        using var service = _customerHost.StartService("Production");

        var created = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Owner,
            TokenFactory.CustomerRole, new { email = OwnerMixed, firstName = "Alice", lastName = "Smith" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var stored = Assert.Single(await RawAsync(service, "customers"));
        Assert.Equal(Owner, stored["email"].AsString);

        var read = await service.Client.SendAsync(Request(HttpMethod.Get, $"api/v1/customers/{Owner}", Owner,
            TokenFactory.CustomerRole));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(Owner, body.RootElement.GetProperty("data").GetProperty("email").GetString());
    }

    /// <summary>The duplicate-identity half: a second casing of the same address is the same account.</summary>
    [Fact]
    public async Task ASecondCasingOfTheSameAddressCannotCreateASecondProfile()
    {
        using var service = _customerHost.StartService("Production");

        await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Owner,
            TokenFactory.CustomerRole, new { email = Owner, firstName = "Alice", lastName = "Smith" }));
        var duplicate = await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Owner,
            TokenFactory.CustomerRole, new { email = OwnerMixed, firstName = "Alice", lastName = "Again" }));

        Assert.NotEqual(HttpStatusCode.Created, duplicate.StatusCode);
        Assert.Single(await RawAsync(service, "customers"));
    }

    [Fact]
    public async Task AMixedCaseRouteFindsTheStoredLowerCaseProfile()
    {
        using var service = _customerHost.StartService("Production");
        await service.Client.SendAsync(Request(HttpMethod.Post, "api/v1/customers", Owner,
            TokenFactory.CustomerRole, new { email = Owner, firstName = "Alice", lastName = "Smith" }));

        var read = await service.Client.SendAsync(Request(HttpMethod.Get, $"api/v1/customers/{OwnerMixed}", Owner,
            TokenFactory.CustomerRole));

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    // ── bookings ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The booking is written by Booking and read by Calendar off the provider's embedded list, so this runs
    /// both services against one database.
    /// </summary>
    [Fact]
    public async Task ABookingMadeWithMixedCaseEmailsShowsOnTheProvidersCalendar()
    {
        using var booking = _bookingHost.StartService("Production");
        await booking.Database.GetCollection<ProviderEntity>("providers").InsertOneAsync(new ProviderEntity
        {
            Id = ObjectId.GenerateNewId(),
            FirstName = "Pat",
            LastName = "Coach",
            Email = Provider,
            TimeZoneId = "UTC",
        });

        var start = NextWeekday(11);
        var booked = await booking.Client.SendAsync(Request(HttpMethod.Post, "api/v1/booking/appointments", Owner,
            TokenFactory.CustomerRole, new
            {
                emailProvider = ProviderMixed,
                emailCustomer = OwnerMixed,
                start,
                end = start.AddHours(1),
                appointmentDescription = "casing probe",
            }));
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);

        var stored = Assert.Single(await RawAsync(booking, "appointments"));
        Assert.Equal(Provider, stored["email_provider"].AsString);
        Assert.Equal(Owner, stored["email_customer"].AsString);

        using var calendar = _calendarHost.StartService("Production", new Dictionary<string, string>
        {
            ["ConnectionStrings:mongodb"] = _bookingHost.ContainerConnectionString!,
            ["MongoDbSettings:DatabaseName"] = booking.DatabaseName,
        });

        var read = await calendar.Client.SendAsync(Request(HttpMethod.Get, $"api/v1/calendar/appointments/{Provider}",
            Provider, TokenFactory.ProviderRole));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        var appointment = Assert.Single(body.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal(Owner, appointment.GetProperty("emailCustomer").GetString());
    }

    // ── erasure ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// ⚠️ A row written before normalisation is still this person's, and an erasure that leaves it has not erased
    /// them. Seeded in two casings, so both the profile and a provider's embedded copies are proved reached.
    /// </summary>
    [Fact]
    public async Task ErasureRemovesALegacyMixedCaseProfileAndScrubsItFromAProvidersAppointments()
    {
        using var service = _customerHost.StartService("Production");
        var bystander = "bob@example.com";

        await service.Database.GetCollection<BsonDocument>("customers").InsertManyAsync(
        [
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "first_name", "Alice" }, { "last_name", "Legacy" },
                { "email", "Alice@X.com" }, { "subscribed_provider_collection", new BsonArray { Provider } },
                { "appointment_identifier_collection", new BsonArray() }
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() }, { "first_name", "Bob" }, { "last_name", "Staying" },
                { "email", bystander }, { "subscribed_provider_collection", new BsonArray() },
                { "appointment_identifier_collection", new BsonArray() }
            }
        ]);

        await service.Database.GetCollection<BsonDocument>("appointments").InsertManyAsync(
        [
            LegacyAppointment("legacy-1", "Alice@X.com"),
            LegacyAppointment("legacy-2", "ALICE@x.COM"),
            LegacyAppointment("bystander-1", bystander)
        ]);

        await service.Database.GetCollection<BsonDocument>("providers").InsertOneAsync(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() }, { "first_name", "Pat" }, { "last_name", "Coach" },
            { "email", Provider },
            { "subscribed_customer_collection", new BsonArray { "Alice@X.com", bystander } },
            {
                "appointments", new BsonArray
                {
                    LegacyAppointment("legacy-1", "Alice@X.com"),
                    LegacyAppointment("legacy-2", "ALICE@x.COM"),
                    LegacyAppointment("bystander-1", bystander)
                }
            }
        });

        var response = await service.Client.SendAsync(Request(HttpMethod.Delete, "api/v1/customers/alice@x.com",
            "alice@x.com", TokenFactory.CustomerRole));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var customers = await RawAsync(service, "customers");
        Assert.Equal(bystander, Assert.Single(customers)["email"].AsString);

        var appointments = await RawAsync(service, "appointments");
        Assert.All(appointments.Where(a => a["identifier"] != "bystander-1"),
            a => Assert.True(AccountErasure.IsTombstone(a["email_customer"].AsString)));
        Assert.Equal(bystander, appointments.Single(a => a["identifier"] == "bystander-1")["email_customer"].AsString);

        var provider = Assert.Single(await RawAsync(service, "providers"));
        var embedded = provider["appointments"].AsBsonArray.Select(a => a.AsBsonDocument).ToList();
        Assert.All(embedded.Where(a => a["identifier"] != "bystander-1"),
            a => Assert.True(AccountErasure.IsTombstone(a["email_customer"].AsString)));
        Assert.Equal(bystander, embedded.Single(a => a["identifier"] == "bystander-1")["email_customer"].AsString);
        Assert.Equal([bystander], provider["subscribed_customer_collection"].AsBsonArray.Select(v => v.AsString));
    }

    private static BsonDocument LegacyAppointment(string identifier, string customerEmail)
    {
        var start = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);
        return new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "identifier", identifier },
            { "email_provider", Provider },
            { "email_customer", customerEmail },
            { "start", start },
            { "end", start.AddHours(1) },
            { "appointment_status", (int)AppointmentStatus.Completed },
        };
    }

    private static DateTime NextWeekday(int hour)
    {
        var date = DateTime.UtcNow.Date.AddDays(3);
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) date = date.AddDays(1);
        return date.AddHours(hour);
    }
}
