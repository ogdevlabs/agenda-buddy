using MongoDB.Bson;

namespace AgendaBuddy.Customer.Domain.Responses;

/// <summary>
/// A customer as seen by a provider they are related to: who they are, how to draw them and how to reach them.
/// </summary>
/// <remarks>
/// <para>
/// Absence is by construction — there is no field for a Stripe id, a payment-method label, consent timestamps or
/// the appointment list, so none can leak through a forgotten filtering step. The phone number is included because
/// this shape is only ever built for a provider the customer subscribes to or has booked with, who needs a way to
/// reach the people on their calendar.
/// </para>
/// <para>
/// <see cref="SubscribedProviderCollection"/> carries at most one entry: the viewing provider's own address,
/// present only when this customer subscribes to them. That is what the client's Message button is gated on,
/// and it tells the viewer nothing they could not learn by trying to send; the customer's other subscriptions
/// are never exposed.
/// </para>
/// </remarks>
public sealed class CustomerContact
{
    public ObjectId Id { get; init; }

    public string? FirstName { get; init; }

    public string? LastName { get; init; }

    public string? Email { get; init; }

    public string? PhoneNumber { get; init; }

    public string AvatarId { get; init; } = string.Empty;

    public List<string> SubscribedProviderCollection { get; init; } = [];

    public static CustomerContact From(CustomerEntity customer, string viewingProviderEmail) => new()
    {
        Id = customer.Id,
        FirstName = customer.FirstName,
        LastName = customer.LastName,
        Email = customer.Email,
        PhoneNumber = customer.PhoneNumber,
        AvatarId = customer.AvatarId,
        SubscribedProviderCollection = SubscribesTo(customer, viewingProviderEmail) ? [viewingProviderEmail] : []
    };

    public static bool SubscribesTo(CustomerEntity customer, string providerEmail) =>
        customer.SubscribedProviderCollection?.Any(email =>
            string.Equals(email, providerEmail, StringComparison.OrdinalIgnoreCase)) == true;
}
