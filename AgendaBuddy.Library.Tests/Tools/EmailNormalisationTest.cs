using System.Text.RegularExpressions;
using AgendaBuddy.Library.Entities;
using AgendaBuddy.Library.Repositories;
using AgendaBuddy.Library.Services;
using AgendaBuddy.Library.Showcase;
using AgendaBuddy.Library.Tools;
using MongoDB.Bson;
using Moq;
using Xunit;

namespace AgendaBuddy.Library.Tests.Tools;

/// <summary>
/// Every email that reaches persistence, a lookup or a cache key takes one canonical form.
/// </summary>
/// <remarks>
/// Identity stores the credential and the JWT <c>sub</c> lower-cased, and every domain lookup is an exact match —
/// so a domain document holding <c>Alice@X.com</c> is invisible to its own owner and can coexist with a second
/// <c>alice@x.com</c> identity.
/// </remarks>
public class EmailNormalisationTest
{
    private const string Mixed = "  Alice@Example.COM ";
    private const string Canonical = "alice@example.com";

    // ── the helper ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Alice@Example.COM", Canonical)]
    [InlineData("  alice@example.com\t", Canonical)]
    [InlineData(Canonical, Canonical)]
    [InlineData("", "")]
    public void NormalizeTrimsAndLowerCases(string input, string expected) =>
        Assert.Equal(expected, Emails.Normalize(input));

    [Fact]
    public void NormalizeLeavesNullAsNull() => Assert.Null(Emails.Normalize(null));

    [Fact]
    public void NormalizeIsCultureInvariant()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            // Turkish lower-cases 'I' to a dotless 'ı', which would make INFO@X.COM a different address.
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            Assert.Equal("info@x.com", Emails.Normalize("INFO@X.COM"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void NormalizeAllCollapsesCasingsOfOneAddress() =>
        Assert.Equal([Canonical, "bob@x.com"], Emails.NormalizeAll(["Alice@Example.com", Canonical, "BOB@x.com"]));

    [Fact]
    public void AnyCaseIsAnAnchoredEscapedCaseInsensitiveMatch()
    {
        var pattern = Emails.AnyCase("A.B+c@X.com");

        Assert.Equal(@"^a\.b\+c@x\.com$", pattern.Pattern);
        Assert.Contains('i', pattern.Options);

        var regex = new Regex(pattern.Pattern, RegexOptions.IgnoreCase);
        Assert.Matches(regex, "A.B+C@x.COM");
        Assert.DoesNotMatch(regex, "aXb+c@x.com");
        Assert.DoesNotMatch(regex, "prefix-a.b+c@x.com");
    }

    // ── entities: every write carries the canonical form ───────────────────────────────────────────

    [Fact]
    public void EntityEmailFieldsAreStoredCanonical()
    {
        Assert.Equal(Canonical, new CustomerEntity { Email = Mixed }.Email);
        Assert.Equal(Canonical, new ProviderEntity { Email = Mixed }.Email);

        var appointment = new AppointmentEntity { EmailCustomer = Mixed, EmailProvider = "Coach@X.com", ProposedBy = Mixed };
        Assert.Equal(Canonical, appointment.EmailCustomer);
        Assert.Equal("coach@x.com", appointment.EmailProvider);
        Assert.Equal(Canonical, appointment.ProposedBy);

        var message = new MessageEntity(Mixed, "Coach@X.com", "hi");
        Assert.Equal(Canonical, message.SenderEmail);
        Assert.Equal("coach@x.com", message.RecipientEmail);

        Assert.Equal(Canonical, new NotificationEntity { RecipientEmail = Mixed }.RecipientEmail);
        Assert.Equal(Canonical, new NoteEntity { ProviderEmail = Mixed }.ProviderEmail);
        Assert.Equal(Canonical, new PaymentEntity { CustomerEmail = Mixed, ProviderEmail = Mixed }.CustomerEmail);
        Assert.Equal(Canonical, new CalendarBlockEntity(Mixed, DateTime.UtcNow, DateTime.UtcNow.AddHours(1)).EmailProvider);
        Assert.Equal(Canonical, new CalendarFeedEntity(Mixed, "hash", "en").OwnerEmail);
        Assert.Equal(Canonical, new ShowcaseVisitEntity { CustomerEmail = Mixed }.CustomerEmail);
        Assert.Equal(Canonical, new ShowcaseBlockEntity { CustomerEmail = Mixed }.CustomerEmail);
        Assert.Equal(Canonical, new ShowcaseReportEntity { ReporterEmail = Mixed }.ReporterEmail);
        Assert.Equal(Canonical, new ProviderShowcaseEntity { ProviderEmail = Mixed }.ProviderEmail);
    }

    [Fact]
    public void SubscriptionListsAreStoredCanonicalAndDeduplicated()
    {
        var customer = new CustomerEntity { SubscribedProviderCollection = ["Coach@X.com", "coach@x.com"] };
        var provider = new ProviderEntity { SubscribedCustomerCollection = [Mixed] };

        Assert.Equal(["coach@x.com"], customer.SubscribedProviderCollection);
        Assert.Equal([Canonical], provider.SubscribedCustomerCollection);
    }

    [Fact]
    public void AMixedCaseDocumentReadFromTheDatabaseIsCanonicalInMemory()
    {
        var document = new BsonDocument { { "_id", ObjectId.GenerateNewId() }, { "email", "Alice@Example.com" } };

        var customer = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<CustomerEntity>(document);

        Assert.Equal(Canonical, customer.Email);
    }

    // ── lookups: every filter carries the canonical form ──────────────────────────────────────────

    [Fact]
    public void FilterByEmailMatchesTheCanonicalForm()
    {
        Assert.Equal(Canonical, SupportTools<CustomerEntity>.FilterByEmail(Mixed)["email"].AsString);
        Assert.Equal(Canonical, SupportTools<AppointmentEntity>.FilterByEmailProvider(Mixed)["email_provider"].AsString);
    }

    [Fact]
    public async Task ProviderServiceWritesAndLooksUpByTheCanonicalForm()
    {
        var repository = new Mock<IRepository<ProviderEntity>>();
        var service = new ProviderService(repository.Object);

        await service.SubscribeCustomerAsync("Coach@X.com", Mixed);
        await service.SetActiveAsync("Coach@X.com", false);
        await service.FindAppointmentsByCustomerAsync(Mixed);

        repository.Verify(r => r.FindOneAndUpdateAsync(
            It.Is<BsonDocument>(f => At(f, "email") == "coach@x.com"),
            It.Is<BsonDocument>(u => At(u, "$addToSet", "subscribed_customer_collection") == Canonical)), Times.Once);
        repository.Verify(r => r.FindOneAndUpdateAsync(
            It.Is<BsonDocument>(f => At(f, "email") == "coach@x.com"),
            It.Is<BsonDocument>(u => u.Contains("$set"))), Times.Once);
        repository.Verify(r => r.FindAllAsync(
            It.Is<BsonDocument>(f => At(f, "appointments.email_customer") == Canonical)), Times.Once);
    }

    [Fact]
    public async Task CustomerServiceWritesAndLooksUpByTheCanonicalForm()
    {
        var repository = new Mock<IRepository<CustomerEntity>>();
        var service = new CustomerService(repository.Object);

        await service.SubscribeToProviderAsync(Mixed, "Coach@X.com");
        await service.UnsubscribeFromProviderAsync(Mixed, "Coach@X.com");

        repository.Verify(r => r.FindOneAndUpdateAsync(
            It.Is<BsonDocument>(f => At(f, "email") == Canonical),
            It.Is<BsonDocument>(u => At(u, "$addToSet", "subscribed_provider_collection") == "coach@x.com")), Times.Once);
        repository.Verify(r => r.FindOneAndUpdateAsync(
            It.Is<BsonDocument>(f => At(f, "email") == Canonical),
            It.Is<BsonDocument>(u => At(u, "$pull", "subscribed_provider_collection") == "coach@x.com")), Times.Once);
    }

    [Fact]
    public async Task CustomerCreatedWithAMixedCaseEmailIsInsertedCanonical()
    {
        var repository = new Mock<IRepository<CustomerEntity>>();
        var service = new CustomerService(repository.Object);

        await service.AddCustomerAsync(new CustomerEntity { FirstName = "A", LastName = "B", Email = "Alice@Example.COM" });

        repository.Verify(r => r.InsertAsync(It.Is<CustomerEntity>(c => c.Email == Canonical)), Times.Once);
    }

    [Fact]
    public async Task BookingOverlapLooksUpByTheCanonicalProvider()
    {
        var repository = new Mock<IRepository<AppointmentEntity>>();
        repository.Setup(r => r.FindAllAsync(It.IsAny<BsonDocument>())).ReturnsAsync([]);
        var service = new BookingService(repository.Object);

        await service.FindOverlappingAppointmentsAsync("Coach@X.com", DateTime.UtcNow, DateTime.UtcNow.AddHours(1));

        repository.Verify(r => r.FindAllAsync(It.Is<BsonDocument>(f => At(f, "email_provider") == "coach@x.com")), Times.Once);
    }

    [Fact]
    public async Task MessageThreadsAreOneConversationWhateverTheCasing()
    {
        var repository = new Mock<IRepository<MessageEntity>>();
        repository.Setup(r => r.FindAllAsync(It.IsAny<BsonDocument>(), It.IsAny<BsonDocument>(), It.IsAny<int>()))
                  .ReturnsAsync([]);
        var service = new MessageService(repository.Object);

        var sent = new MessageEntity("Alice@Example.com", "coach@x.com", "hi");
        await service.SendMessageAsync(sent);
        await service.GetThreadAsync("COACH@X.COM", Canonical);
        await service.GetInboxAsync(Mixed);

        repository.Verify(r => r.FindAllAsync(
            It.Is<BsonDocument>(f => f.Contains("thread_id") && f["thread_id"] == sent.ThreadId),
            It.IsAny<BsonDocument>(), It.IsAny<int>()), Times.Once);
        repository.Verify(r => r.FindAllAsync(
            It.Is<BsonDocument>(f => f.Contains("$or")
                && f["$or"][0]["recipient_email"] == Canonical
                && f["$or"][1]["sender_email"] == Canonical),
            It.IsAny<BsonDocument>(), It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task NotificationsAreReadByTheCanonicalRecipient()
    {
        var repository = new Mock<IRepository<NotificationEntity>>();
        repository.Setup(r => r.FindAllAsync(It.IsAny<BsonDocument>(), It.IsAny<BsonDocument>(), It.IsAny<int>()))
                  .ReturnsAsync([]);
        var service = new NotificationService(repository.Object);

        await service.GetForRecipientAsync(Mixed);

        repository.Verify(r => r.FindAllAsync(
            It.Is<BsonDocument>(f => At(f, "recipient_email") == Canonical),
            It.IsAny<BsonDocument>(), It.IsAny<int>()), Times.Once);
    }

    /// <summary>The value at a path of nested document keys, or <see cref="BsonNull"/> where any key is absent.</summary>
    private static BsonValue At(BsonDocument document, params string[] path)
    {
        BsonValue current = document;
        foreach (var key in path)
        {
            if (!current.IsBsonDocument || !current.AsBsonDocument.Contains(key))
                return BsonNull.Value;
            current = current[key];
        }

        return current;
    }
}
